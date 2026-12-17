using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Shaders;
using VRageMath;

partial class Program {
static unsafe void ResidentDeltaChecks(NativeBackend backend,Func<byte[]> draw,Action<bool,string> check,
    NativePassActor control,NativeGpuOpaqueActor input,byte[] placeholder,NativePassFrame frame,
    NativePassView[] views,NativeGpuOpaqueView[] gpuViews,VulkanShaderLibrary library){
    bool deltas=Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_RESIDENT_DELTAS")=="1";input.Colour[3]=1;
    backend.ClearGpuScene();backend.ClearPassFrame();
    backend.UploadTexture(14,1,1,0,new byte[]{210,35,70,0},true);
    NativePassPart Part(ulong texture)=>new(){Mesh=1,Color=texture,Normal=11,Extensions=12,First=0,Count=3,Material=10,Flags=2};
    byte[] Oracle(ulong texture,out float[] depth){
        ulong model=backend.RegisterPassModel(new[]{Part(texture)}),family=backend.RegisterPassFamily(Array.Empty<float>());backend.BindPassLevel(family,0,model);
        var actor=control;actor.Handle=0;actor.Owner=11000;actor.Family=family;actor.AppearanceCount=0;actor.Handle=backend.RegisterPassActor(ref actor,Array.Empty<NativePassAppearance>());
        backend.BeginPacketCollection();backend.PreparePassFrame(ref frame,views,views.Length);backend.PublishPassFrame(Array.Empty<NativePassQueryResult>(),0);var image=draw();depth=backend.ReadbackShadow(0,256);
        backend.RemovePassResource(2,actor.Handle);backend.ClearPassFrame();return image;
    }
    var first=Oracle(10,out var firstDepth);var second=Oracle(14,out var secondDepth);check(!first.SequenceEqual(second),"resident delta fixture has distinct material images");
    ulong a=backend.RegisterGpuModel(new[]{Part(10)},false),b=backend.RegisterGpuModel(new[]{Part(14)},false);
    ulong fa=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{a}),fb=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{b});
    var actor=new NativeGpuSceneActor{Family=fa,Group=701,SourceCount=1,Input=input,Selector=new(){Other=-1}};actor.Input.Owner=11000;
    for(int i=0;i<128;i++)actor.Object[i]=placeholder[i];actor.Handle=backend.RegisterGpuActor(ref actor,Array.Empty<NativeGpuOpaqueAppearance>());
    var dormant=actor;dormant.Handle=0;dormant.Family=fb;dormant.Group=702;dormant.Input.Owner=11001;dormant.Input.Flags&=~1u;dormant.Handle=backend.RegisterGpuActor(ref dormant,Array.Empty<NativeGpuOpaqueAppearance>());
    backend.PublishGpuScene(2,0,0);uint epoch=12000;
    byte[] Frame(){backend.BeginPacketCollection();var f=new NativeGpuOpaqueFrame{Epoch=++epoch,Coefficient=1,DistanceMult=1,Flags=3};backend.QueueGpuSceneFrame(ref f,gpuViews);backend.PublishGpuVisibility(Array.Empty<NativePassQueryResult>());return draw();}
    check(Frame().SequenceEqual(first),"resident delta initial family matches native control");var publications=backend.GetGpuTopologyCounts()[5];
    for(int turn=0;turn<4;turn++){
        actor.Family=turn%2==0?fb:fa;backend.UpdateGpuActors(new[]{actor},Array.Empty<NativeGpuOpaqueAppearance>());
        var expected=turn%2==0?second:first;var depth=turn%2==0?secondDepth:firstDepth;
        for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(expected),"published family rebind preserves exact colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(depth),"published family rebind preserves exact depth in slot "+slot);}
    }
    if(deltas)check(backend.GetGpuTopologyCounts()[5]==publications,"existing family rebinds retain publication and GPU buffers");
    actor.Group=702;backend.UpdateGpuActors(new[]{actor},Array.Empty<NativeGpuOpaqueAppearance>());Frame();var queries=backend.GetGpuQueries(gpuViews);
    check(queries.Length==1&&queries[0].Group==702,"root rebind updates sparse query ownership and removes empty root");
    backend.BeginPacketCollection();var hiddenFrame=new NativeGpuOpaqueFrame{Epoch=++epoch,Coefficient=1,DistanceMult=1,Flags=3};backend.QueueGpuSceneFrame(ref hiddenFrame,gpuViews);backend.PublishGpuVisibility(new[]{new NativePassQueryResult{Group=702,HiddenViews=1}});
    check(!draw().SequenceEqual(first),"new root visibility applies to rebound actor");check(backend.ReadbackShadow(0,256).SequenceEqual(firstDepth),"root rebind keeps main and caster visibility independent");
    check(Frame().SequenceEqual(first)&&Frame().SequenceEqual(first),"root rebind restores exact colour in both slots");
    if(deltas)check(backend.GetGpuTopologyCounts()[5]==publications,"root rebind retains immutable publication");
    var selector=backend.GetGpuSelector(actor.Handle);check(selector.Initialized!=0&&selector.Epoch==epoch,"resident rebind selector advances exactly once at current epoch");
    if(Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_OWNED_INPUTS")=="1"){
        backend.UploadTexture(15,1,1,0,new byte[]{30,190,75,0},true);var third=Oracle(15,out var thirdDepth);
        ulong c=backend.RegisterGpuModel(new[]{Part(15)},false),fc=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{c});
        for(int turn=0;turn<4;turn++){actor.Family=turn%2==0?fc:fa;backend.UpdateGpuActors(new[]{actor},Array.Empty<NativeGpuOpaqueAppearance>());
            for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(turn%2==0?third:first),"exclusive new binding family matches native colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(turn%2==0?thirdDepth:firstDepth),"exclusive binding retains depth in slot "+slot);}}
        check(backend.GetGpuTopologyCounts()[5]==publications,"exclusive texture-only families retain publication and selector buffers");
        dormant.Family=fa;backend.UpdateGpuActors(new[]{dormant},Array.Empty<NativeGpuOpaqueAppearance>());Frame();
        actor.Family=fc;backend.UpdateGpuActors(new[]{actor},Array.Empty<NativeGpuOpaqueAppearance>());
        check(Frame().SequenceEqual(third)&&Frame().SequenceEqual(third),"shared-family cold fallback preserves rebound colour in both slots");
        check(backend.GetGpuTopologyCounts()[5]==publications+1,"invisible shared owner prevents exclusive binding replacement");
        actor.Input.Flags&=~1u;dormant.Input.Flags|=1u;backend.UpdateGpuActors(new[]{actor,dormant},Array.Empty<NativeGpuOpaqueAppearance>());
        check(Frame().SequenceEqual(first)&&Frame().SequenceEqual(first),"shared family retains original texture when dormant owner becomes visible");
        // A family new to the publication joins it in place; a NEW family owns its batches, so this appends one too.
        if(deltas&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES")!="0"&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_IN_PLACE")!="0"){
            publications=backend.GetGpuTopologyCounts()[5];
            ulong d=backend.RegisterGpuModel(new[]{Part(14)},false),fd=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{d});
            dormant.Input.Flags&=~1u;backend.UpdateGpuActors(new[]{dormant},Array.Empty<NativeGpuOpaqueAppearance>());
            var newcomer=actor;newcomer.Handle=0;newcomer.Family=fd;newcomer.Group=703;newcomer.Input.Owner=11002;newcomer.Input.Flags|=1u;newcomer.Handle=backend.RegisterGpuActor(ref newcomer,Array.Empty<NativeGpuOpaqueAppearance>());
            for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(second),"a NEW family appended in place matches native colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(secondDepth),"a NEW family appended in place matches native depth in slot "+slot);}
            check(backend.GetGpuTopologyCounts()[5]==publications,"a NEW family new to the publication appends in place ("+(backend.GetGpuTopologyCounts()[5]-publications)+" publications)");
            backend.RemoveGpuResource(2,newcomer.Handle);check(Frame().SequenceEqual(Frame()),"removing the appended family's actor settles");
        }
    }
    backend.ClearGpuScene();

    byte[] Source(float x){var bytes=new byte[64];BitConverter.GetBytes(1f).CopyTo(bytes,0);BitConverter.GetBytes(1f).CopyTo(bytes,20);BitConverter.GetBytes(1f).CopyTo(bytes,40);BitConverter.GetBytes(x).CopyTo(bytes,12);return bytes;}
    var sa=Source(0);var sb=Source(.5f);var constants=WorldConstants.Object(library.Load(WorldShaderVariants.Materials.Single(v=>v.Id==2).Vertex).Layout,MatrixD.CreateTranslation(0,0,-5),Vector3.One,Vector3.Zero,0,0);
    byte[] OldOracle(byte[] source,out float[] depth){backend.BeginPacketCollection();backend.AddWorldPacket(2,3,10,11,12,0,constants,source,1,0,1,new Vector3(0,0,-5),2,false);var image=draw();depth=backend.ReadbackShadow(0,256);return image;}
    var oldFirst=OldOracle(sa,out var oldFirstDepth);var oldSecond=OldOracle(sb,out var oldSecondDepth);
    var sc=Source(.25f);var oldThird=OldOracle(sc,out var oldThirdDepth);backend.BeginPacketCollection();var none=draw();check(!none.SequenceEqual(oldFirst)&&!oldThird.SequenceEqual(oldFirst),"in-place membership fixture has distinct images");check(!oldFirst.SequenceEqual(oldSecond),"source rebind fixture has distinct transforms");
    var oldPart=new NativePassPart{Mesh=3,Color=10,Normal=11,Extensions=12,First=0,Count=3,Material=10,Shader=2,Flags=2|8};
    var oldModel=backend.RegisterGpuModel(new[]{oldPart},true);var oldFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{oldModel});var sourceA=backend.RegisterGpuSource(sa,false);var sourceB=backend.RegisterGpuSource(sb,false);
    actor=new(){Family=oldFamily,Source=sourceA,SourceCount=1,Input=input,Selector=new(){Other=-1}};actor.Input.Owner=12000;actor.Input.Flags|=2;actor.Input.Inverse[0]=actor.Input.Inverse[5]=actor.Input.Inverse[10]=1;
    for(int i=0;i<128;i++)actor.Object[i]=constants[i];actor.Handle=backend.RegisterGpuActor(ref actor,Array.Empty<NativeGpuOpaqueAppearance>());
    dormant=actor;dormant.Handle=0;dormant.Input.Owner=12001;dormant.Input.Flags&=~1u;dormant.Source=sourceB;backend.RegisterGpuActor(ref dormant,Array.Empty<NativeGpuOpaqueAppearance>());backend.PublishGpuScene(2,0,0);
    check(Frame().SequenceEqual(oldFirst),"resident source initial image matches OLD control");publications=backend.GetGpuTopologyCounts()[5];
    for(int turn=0;turn<4;turn++){actor.Source=turn%2==0?sourceB:sourceA;backend.UpdateGpuActors(new[]{actor},Array.Empty<NativeGpuOpaqueAppearance>());for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(turn%2==0?oldSecond:oldFirst),"resident source rebind matches OLD colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(turn%2==0?oldSecondDepth:oldFirstDepth),"resident source rebind matches OLD depth in slot "+slot);}}
    if(deltas)check(backend.GetGpuTopologyCounts()[5]==publications,"existing source rebind retains publication and GPU selectors");
    if(deltas&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_IN_PLACE")!="0"){
        // In-place membership: a removal leaves an invisible slot, and an actor of a published family takes a spare
        // slot, appending its new instance source, without republishing.
        backend.RemoveGpuResource(2,actor.Handle);
        for(int slot=0;slot<2;slot++)check(Frame().SequenceEqual(none),"in-place removal leaves no geometry in slot "+slot);
        var sourceC=backend.RegisterGpuSource(sc,false);var added=actor;added.Handle=0;added.Input.Owner=12002;added.Source=sourceC;added.Handle=backend.RegisterGpuActor(ref added,Array.Empty<NativeGpuOpaqueAppearance>());
        for(int slot=0;slot<2;slot++){check(Frame().SequenceEqual(oldThird),"in-place addition with an appended source matches OLD colour in slot "+slot);check(backend.ReadbackShadow(0,256).SequenceEqual(oldThirdDepth),"in-place addition matches OLD depth in slot "+slot);}
        for(int turn=0;turn<6;turn++){backend.RemoveGpuResource(2,added.Handle);added.Handle=0;added.Input.Owner=(uint)(12010+turn);added.Source=turn%2==0?sourceA:sourceC;added.Handle=backend.RegisterGpuActor(ref added,Array.Empty<NativeGpuOpaqueAppearance>());
            check(Frame().SequenceEqual(turn%2==0?oldFirst:oldThird)&&Frame().SequenceEqual(turn%2==0?oldFirst:oldThird),"in-place remove/add churn matches OLD colour, turn "+turn);}
        check(backend.GetGpuTopologyCounts()[5]==publications,"in-place membership changes retain the publication");
        // Several additions in one frame each take their own slot, and spare slots never count as removed actors.
        // Run with SE_VULKAN_GPU_OPAQUE_SPARE_SLOTS=1 too: then every free slot is needed (or the publication falls back).
        backend.RemoveGpuResource(2,added.Handle);check(Frame().SequenceEqual(none),"in-place removal before a multi-addition frame");
        // Hidden actors interleave with the visible one, so any slot collision leaves the visible actor overwritten.
        var hidden=new ulong[2];for(int h=0;h<2;h++){if(h==1){added.Handle=0;added.Input.Owner=12030;added.Source=sourceC;added.Handle=backend.RegisterGpuActor(ref added,Array.Empty<NativeGpuOpaqueAppearance>());}
            var extra=added;extra.Handle=0;extra.Input.Owner=(uint)(12020+h);extra.Input.Flags&=~1u;extra.Source=sourceA;hidden[h]=backend.RegisterGpuActor(ref extra,Array.Empty<NativeGpuOpaqueAppearance>());}
        check(Frame().SequenceEqual(oldThird)&&Frame().SequenceEqual(oldThird),"three in-place additions in one frame take separate slots");
        foreach(var h in hidden)backend.RemoveGpuResource(2,h);publications=backend.GetGpuTopologyCounts()[5];
        // A family that is not published yet falls back to one full publication.
        var freshModel=backend.RegisterGpuModel(new[]{oldPart},true);var freshFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{freshModel});
        backend.RemoveGpuResource(2,added.Handle);var fresh=actor;fresh.Handle=0;fresh.Input.Owner=12100;fresh.Family=freshFamily;fresh.Source=sourceB;fresh.Handle=backend.RegisterGpuActor(ref fresh,Array.Empty<NativeGpuOpaqueAppearance>());
        // Hidden ballast of the old family, published with the fresh one, so nearly every spare slot copies the old
        // family and the fresh family's batch range holds about one actor.
        // The crowd family draws with another OLD pipeline, so it owns its own batch range.
        var crowdPart=oldPart;crowdPart.Shader=0;var crowdFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{backend.RegisterGpuModel(new[]{crowdPart},true)});
        var seed=actor;seed.Handle=0;seed.Input.Owner=12299;seed.Input.Flags&=~1u;seed.Family=crowdFamily;seed.Source=sourceA;seed.Handle=backend.RegisterGpuActor(ref seed,Array.Empty<NativeGpuOpaqueAppearance>());
        var ballast=new ulong[200];for(int h=0;h<ballast.Length;h++){var extra=actor;extra.Handle=0;extra.Input.Owner=(uint)(12300+h);extra.Input.Flags&=~1u;extra.Source=sourceA;ballast[h]=backend.RegisterGpuActor(ref extra,Array.Empty<NativeGpuOpaqueAppearance>());}
        check(Frame().SequenceEqual(oldSecond)&&Frame().SequenceEqual(oldSecond),"unpublished family republishes and matches OLD colour");
        check(backend.GetGpuTopologyCounts()[5]==publications+1,"unpublished family costs exactly one publication");
        // A family that outgrows its batch range by taking spare slots copied from another family re-cuts the
        // argument arena in place instead of republishing (default spare count only: one spare cannot hold them).
        if(Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_SPARE_SLOTS")==null&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_RANGE_REPARTITION")!="0"){
            publications=backend.GetGpuTopologyCounts()[5];var crowd=new ulong[50];bool detail=Environment.GetEnvironmentVariable("SE_VULKAN_CPU_DETAIL")=="1";ulong recuts=detail?backend.GetGpuCpuCosts()[38]:0;
            for(int h=0;h<crowd.Length;h++){var extra=seed;extra.Handle=0;extra.Input.Owner=(uint)(12200+h);extra.Input.Flags&=~1u;crowd[h]=backend.RegisterGpuActor(ref extra,Array.Empty<NativeGpuOpaqueAppearance>());}
            check(Frame().SequenceEqual(oldSecond)&&Frame().SequenceEqual(oldSecond),"a family outgrowing its batch range keeps the OLD image");
            check(backend.GetGpuTopologyCounts()[5]==publications,"a batch range overflow re-cuts the arena without a publication ("+(backend.GetGpuTopologyCounts()[5]-publications)+" publications)");
            if(detail)check(backend.GetGpuCpuCosts()[38]>recuts,"the crowd overflowed its batch range and re-cut the arena");
            foreach(var h in crowd)backend.RemoveGpuResource(2,h);check(Frame().SequenceEqual(oldSecond),"removing the crowd keeps the OLD image");
        }
        foreach(var h in ballast)backend.RemoveGpuResource(2,h);backend.RemoveGpuResource(2,seed.Handle);
        // A published family with no actors at the next publication stays published, so its returning actors
        // place in place instead of counting as a new family again.
        if(Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_RETAIN_FAMILIES")!="0"){
            backend.RemoveGpuResource(2,fresh.Handle);check(Frame().SequenceEqual(none),"the fresh family's last actor leaves");
            publications=backend.GetGpuTopologyCounts()[5];
            var laterFamily=backend.RegisterGpuFamily(Array.Empty<float>(),new[]{backend.RegisterGpuModel(new[]{oldPart},true)});
            var later=actor;later.Handle=0;later.Input.Owner=12400;later.Family=laterFamily;later.Source=sourceB;later.Handle=backend.RegisterGpuActor(ref later,Array.Empty<NativeGpuOpaqueAppearance>());
            // A new family joins the publication in place (gpu_scene_append_families) unless appends are off.
            bool appends=Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES")!="0"&&Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_OWNED_INPUTS")=="1";ulong familyCost=appends?0ul:1ul;
            check(Frame().SequenceEqual(oldSecond)&&backend.GetGpuTopologyCounts()[5]==publications+familyCost,"another new family "+(appends?"appends in place":"publishes once")+" while the fresh family has no actors ("+(backend.GetGpuTopologyCounts()[5]-publications)+" publications)");
            backend.RemoveGpuResource(2,later.Handle);fresh.Handle=0;fresh.Input.Owner=12401;fresh.Handle=backend.RegisterGpuActor(ref fresh,Array.Empty<NativeGpuOpaqueAppearance>());
            check(Frame().SequenceEqual(oldSecond)&&Frame().SequenceEqual(oldSecond),"a returning actor of a retained family matches OLD colour");
            check(backend.GetGpuTopologyCounts()[5]==publications+familyCost,"a retained family's returning actor places without a publication ("+(backend.GetGpuTopologyCounts()[5]-publications)+" publications)");
        }
    }
    backend.ClearGpuScene();
}
}
