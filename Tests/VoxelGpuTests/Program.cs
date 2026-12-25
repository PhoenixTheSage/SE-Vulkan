using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRage.Import;
using VRage.Library.Collections;
using VRageMath;
using VRageMath.PackedVector;
using VRageRender;
using VRageRender.Messages;
using VRageRender.Voxels;

class Program
{
    static int Main(string[] args){string bin=Path.GetFullPath(args[0]);AssemblyLoadContext.Default.Resolving+=(_,n)=>{string path=Path.Combine(bin,n.Name+".dll");return File.Exists(path)?AssemblyLoadContext.Default.LoadFromAssemblyPath(path):null;};return Run(bin);}
    [MethodImpl(MethodImplOptions.NoInlining)]
    static unsafe int Run(string bin)
    {
        int checks=0;void Check(bool ok,string text){if(!ok)throw new Exception(text);checks++;Console.WriteLine("PASS "+text);}
        string output=Path.GetFullPath("TestResults/VoxelGpuTests");Directory.CreateDirectory(output);
        var library=new VulkanShaderLibrary(Path.GetFullPath("Assets/Shaders/Vanilla"),Path.Combine(bin,"../Content/Shaders"),Path.Combine(bin,"VRage.Render11.dll"));
        using var backend=new NativeBackend(null);backend.Create(64,64,0,true,Path.Combine(output,"Cache"));backend.InitializeGBuffer(library.Load(VanillaGBufferShaders.VertexId),library.Load(VanillaGBufferShaders.PixelId));backend.ConfigureWorld(library,Path.Combine(bin,"../Content/Shaders"));
        backend.WorldRecipesEnabled=true;
        Check(backend.WorldLayouts.Count==620,"world, OLD cutout, mesh decal, distance-fade and voxel/depth pipelines initialize (the count WorldPassGpuTests asserts)");Check(Marshal.SizeOf<MyVertexFormatVoxelSingleData>()==24,"stock voxel vertex packing");
        var constantRandom=new Random(26417);bool exactConstants=true;
        foreach(uint pipeline in new[]{20u,21u})for(int sample=0;sample<512;++sample)
        {
            double Next()=>constantRandom.NextDouble()*200000-100000;
            MatrixD transform=MatrixD.CreateScale(Next(),Next(),Next())*MatrixD.CreateFromYawPitchRoll(Next(),Next(),Next())*MatrixD.CreateTranslation(Next(),Next(),Next());
            var offset=new Vector3D(Next(),Next(),Next());var sphereCenter=new Vector3D(Next(),Next(),Next());int lod=sample%16;float dither=(float)Next();float? radius=sample%2==0?null:(float)Math.Abs(Next());
            var reference=VulkanVoxelMaterials.ObjectReflected(backend.WorldLayouts[pipeline],transform,offset,lod,dither,radius,sphereCenter);
            var direct=VoxelObjectConstants.Write(backend.WorldLayouts[pipeline],transform,offset,lod,dither,radius,sphereCenter);
            exactConstants &= reference.SequenceEqual(direct);
        }
        Check(exactConstants,"1024 varied single/multi voxel object blocks match reflected bytes including padding");
        var invalidLayout=JsonSerializer.Deserialize<ShaderMetadata>(JsonSerializer.Serialize(backend.WorldLayouts[20]));
        var invalidField=invalidLayout.Descriptors.Single(d=>d.Name=="Object").Members.Single(m=>m.Name=="object_").Members.Single(m=>m.Name=="voxel_scale");invalidField.Type="int32";
        bool invalidConstants=false;try{VoxelObjectConstants.Write(invalidLayout,MatrixD.Identity,Vector3D.Zero,0,0,null,Vector3D.Zero);}catch(InvalidDataException){invalidConstants=true;}
        Check(invalidConstants,"specialized voxel constants reject incompatible reflected field types");
        MyVertexFormatVoxelSingleData V(float x,float y,int weight=0)=>new(){Position=new Vector3(x,y,-3),Material=new Byte4{PackedValue=(uint)(0|1<<8|2<<16|weight<<24)},PackedNormal=new Byte4{PackedValue=VF_Packer.PackNormal(Vector3.Backward)}};
        var vertices=new[]{V(-1,-1),V(1,-1,1),V(0,1,2)};uint[] indices={0,1,2};byte[] constants=new byte[30720];
        void Floats(int at,params float[] f){foreach(float v in f){Buffer.BlockCopy(BitConverter.GetBytes(v),0,constants,at,4);at+=4;}}
        void Int(int at,int v)=>Buffer.BlockCopy(BitConverter.GetBytes(v),0,constants,at,4);
        for(int material=0;material<3;++material)
        {
            int at=material*240;for(int t=0;t<2;++t)Floats(at+t*64,1,100,2,2,.1f,1000,1,1,.01f,5000,2,0,.001f,10000,3,1);Int(at+140,1);
            for(int level=0;level<3;++level)for(int role=0;role<6;++role)Int(at+144+32*level+role*4,material*6+level*2+(role%2));
        }
        byte[] cm=new byte[72],ng=new byte[72],ext=new byte[72];for(int i=0;i<18;++i){cm[i*4+i/6]=220;ng[i*4]=128;ng[i*4+1]=128;ng[i*4+2]=255;ng[i*4+3]=50;ext[i*4]=255;}
        backend.BeginUploads();backend.UploadVoxelArray(100,1,1,0,true,18,1,cm);backend.UploadVoxelArray(101,1,1,0,false,18,1,ng);backend.UploadVoxelArray(102,1,1,0,false,18,1,ext);backend.SetVoxelMaterial(103,constants,new ulong[]{100,101,102});backend.UploadVoxelMesh(104,vertices,indices);backend.EndUploads();
        Check(backend.GetWorkStats().UploadBatches==1,"voxel geometry and three material arrays share one upload batch");
        Check(backend.GetVoxelStats().Meshes==1,"voxel mesh counters use the vertex contract rather than a handle namespace");
        bool invalidMips=false;try{backend.UploadVoxelArray(199,1,1,0,false,1,2,new byte[8]);}catch(InvalidOperationException){invalidMips=true;}Check(invalidMips,"invalid mip count is rejected before Vulkan allocation");
        MatrixD projection=MatrixD.CreatePerspectiveFieldOfView(Math.PI/2,1,.1,100);projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;
        var light=MyEnvironmentLightData.Default;light.SunLightDirection=Vector3.Forward;light.SunColorRaw=new Vector3(2);light.SunDiffuseFactor=1;light.SunDiscIntensity=0;
        byte[] Render(uint pipeline=20,MatrixD? world=null,int lod=0,float dither=0,bool shadows=false,float? spherize=null,Vector3D spherizeCenter=default)
        {
            backend.BeginPacketCollection();backend.AddWorldPacket(pipeline,104,103,0,0,0,VulkanVoxelMaterials.Object(backend.WorldLayouts[pipeline],world??MatrixD.Identity,Vector3D.Zero,lod,dither,spherize,spherizeCenter),null,1,shadows?0u:512u);
            if(shadows){var matrices=new List<float>();for(int c=0;c<4;++c)matrices.AddRange(NativeBackend.MatrixValues(MatrixD.CreateOrthographic(6,6,.1,20)));backend.SetShadowCascades(matrices.ToArray(),new[]{5f,10f,15f,20f});}else backend.SetShadowCascades(Array.Empty<float>(),Array.Empty<float>());
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"voxel frame begins");backend.RequestReadback();backend.EndFrame();return backend.Readback(64,64);
        }
        int center=(32*64+32)*4;byte[] single=Render();VoxelObjectConstants.Enabled=false;byte[] reflectedPixels=Render();VoxelObjectConstants.Enabled=true;Check(single.SequenceEqual(reflectedPixels),"cached and reflected voxel object writers produce exact GPU pixels");Check(single[center]>single[center+1]+25,"stock single triplanar material produces red pixels");
        byte[] multi=Render(21);Check(multi[center+1]>single[center+1]+20&&multi[center+2]>single[center+2]+20,"stock three-material interpolation blends independent layers");
        backend.SetVoxelShaderQuality(MyRenderQualityEnum.LOW);var lowVoxel=Render(21,shadows:true);
        backend.SetVoxelShaderQuality(MyRenderQualityEnum.NORMAL);Render(21,shadows:true);
        backend.SetVoxelShaderQuality(MyRenderQualityEnum.HIGH);
        Check(lowVoxel.Any(v=>v>0)&&Render(21).SequenceEqual(multi),"voxel shader quality switches main and depth passes and restores high pixels");
        backend.BeginUploads();backend.UploadTexture(110,1,1,0,new byte[]{220,0,0,0},true);backend.UploadTexture(111,2,2,0,Enumerable.Range(0,4).SelectMany(_=>new byte[]{0,220,0,0}).ToArray(),true);backend.UploadTexture(112,4,4,2,new byte[]{31,0,31,0,0,0,0,0},true);
        backend.BuildVoxelArray(100,8,true,Enumerable.Range(0,18).Select(i=>i<6?110UL:i<12?111UL:112UL).ToArray());backend.EndUploads();
        byte[] normalized=Render();Check(Math.Abs(normalized[center]-single[center])<5,"GPU normalization preserves sRGB color and zero-alpha material channels");
        byte[] normalizedBlend=Render(21);Check(normalizedBlend[center+1]>20&&normalizedBlend[center+2]>20,"mixed DDS sizes, BC1/RGBA formats and missing mip chains normalize with generated mips");
        byte[] shadow=Render(21,shadows:true);Check(shadow.Any(v=>v>0),"single/multi depth partners replay into cascades");
        byte[] faded=Render(dither:.5f);Check(single.Where((v,i)=>i%4!=3&&v!=faded[i]).Count()>100,"voxel construction/transition dithering changes coverage");
        byte[] scaled=Render(world:MatrixD.CreateScale(2)*MatrixD.CreateTranslation(0,0,3),lod:1);Check(scaled.Where((v,i)=>v!=single[i]).Count()>100,"LOD scale and object constants move voxel pixels");
        // Resident voxel cells: native writes each part's object block from one cell record. Same pixels as the packet.
        Check(backend.VoxelCellsAvailable,"resident voxel cells are available on the recipe blob queue");
        backend.SetVoxelLayout(0,VoxelObjectConstants.Describe(backend.WorldLayouts[20]));backend.SetVoxelLayout(1,VoxelObjectConstants.Describe(backend.WorldLayouts[21]));
        ulong cellHandle=0;
        byte[] RenderResident(uint pipeline=20,MatrixD? world=null,int lod=0,float dither=0,bool shadows=false,float? spherize=null,Vector3D spherizeCenter=default,bool commit=true)
        {
            backend.BeginPacketCollection();uint layout=pipeline==20?0u:1u;
            if(commit){NativeBackend.WorldRecipe recipe=null;recipe=backend.EnsureWorldRecipe(ref recipe,pipeline,104,103,0,0,0,VoxelObjectConstants.Size(backend.WorldLayouts[pipeline]));
                backend.CommitVoxelCell(++cellHandle,new List<NativeVoxelPart>{new NativeVoxelPart{Recipe=recipe.NativeHandle,Layout=layout}});}
            ref var r=ref backend.AddVoxelRecord();VulkanVoxels.FillRecord(ref r,cellHandle,world??MatrixD.Identity,Vector3D.Zero,lod,dither,spherize,spherizeCenter);
            r.Flags=shadows?0u:512u;r.Cascades=0xFF;r.Radius=-1;
            if(shadows){var matrices=new List<float>();for(int c=0;c<4;++c)matrices.AddRange(NativeBackend.MatrixValues(MatrixD.CreateOrthographic(6,6,.1,20)));backend.SetShadowCascades(matrices.ToArray(),new[]{5f,10f,15f,20f});}else backend.SetShadowCascades(Array.Empty<float>(),Array.Empty<float>());
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"resident voxel frame begins");backend.RequestReadback();backend.EndFrame();return backend.Readback(64,64);
        }
        // SE_VULKAN_VOXEL_INDEXED=1: resident cells draw through the draw-index twins while packets keep the per-draw
        // path, so every resident-versus-packet pixel check below compares the two paths.
        bool indexed=NativeBackend.VoxelIndexedRequested;ulong IndexedRuns()=>backend.GetVoxelCellStats().IndexedRunsTotal;ulong IndexedDraws()=>backend.GetVoxelCellStats().IndexedDrawsTotal;
        // SE_VULKAN_VOXEL_BINDLESS=1: the twins are bindless and resident main-view cells draw from resident per-part
        // commands, one indirect draw per bucket, across material groups.
        bool residentMode=NativeBackend.VoxelResidentRequested;
        if(indexed)Check(backend.VoxelIndexedStatus==(residentMode?"tier 2 resident active":"tier 2 active"),"voxel draw-index twins install for the high tier: "+backend.VoxelIndexedStatus);
        // Resident cascades (default with the bindless twins): the shadow voxel pipelines take their draw-index twins,
        // so the cascade shadow check below compares the resident cascade buckets with the per-draw packets.
        if(NativeBackend.VoxelShadowResidentRequested)Check(backend.VoxelShadowStatus=="tier 2 active","voxel shadow twins install for the high tier: "+backend.VoxelShadowStatus);
        ulong runsBefore=IndexedRuns();
        Check(RenderResident().SequenceEqual(single),"a resident single-material cell draws the packet path's exact pixels");
        if(indexed)Check(IndexedRuns()==runsBefore+1,"the resident cell drew through one indirect run");
        var residentStats=backend.GetVoxelCellStats();Check(residentStats.Draws==1&&residentStats.Records==1&&residentStats.Stale==0&&residentStats.Cells==1,"one record emits its committed part");
        Check(RenderResident(21).SequenceEqual(Render(21)),"a resident three-material cell draws the packet path's exact pixels");
        Check(RenderResident(21,shadows:true).SequenceEqual(Render(21,shadows:true)),"resident cells cast the packet path's cascade shadows");
        Check(RenderResident(dither:.5f).SequenceEqual(faded),"resident dithering matches the packet path");
        Check(RenderResident(world:MatrixD.CreateScale(2)*MatrixD.CreateTranslation(0,0,3),lod:1).SequenceEqual(scaled),"resident LOD scale and offset match the packet path");
        Check(RenderResident(spherize:2,spherizeCenter:new Vector3D(0,0,-5)).SequenceEqual(Render(spherize:2,spherizeCenter:new Vector3D(0,0,-5))),"resident spherization matches the packet path");
        Check(RenderResident(commit:false).SequenceEqual(single)&&backend.GetVoxelCellStats().Cells==6,"a committed cell keeps drawing without recommitting");
        backend.RemoveVoxelCell(cellHandle);var removedPixels=RenderResident(commit:false);residentStats=backend.GetVoxelCellStats();
        Check(residentStats.Draws==0&&residentStats.Stale==1&&!removedPixels.SequenceEqual(single),"a removed cell's record draws nothing");
        if(indexed)
        {
            // Three cells of one material on one geometry page merge into one run; the merged frame matches the per-draw
            // packets of the same three objects.
            NativeBackend.WorldRecipe shared=null;shared=backend.EnsureWorldRecipe(ref shared,20,104,103,0,0,0,VoxelObjectConstants.Size(backend.WorldLayouts[20]));
            var places=new[]{MatrixD.CreateTranslation(-1.2,0,0),MatrixD.Identity,MatrixD.CreateTranslation(1.2,0,-1)};
            byte[] Frame(bool resident)
            {
                backend.BeginPacketCollection();
                for(int c=0;c<3;++c)
                {
                    if(resident){backend.CommitVoxelCell(3000+(ulong)c,new List<NativeVoxelPart>{new NativeVoxelPart{Recipe=shared.NativeHandle,Layout=0}});
                        ref var r=ref backend.AddVoxelRecord();VulkanVoxels.FillRecord(ref r,3000+(ulong)c,places[c],Vector3D.Zero,0,0,null,default);r.Flags=512u;r.Cascades=0xFF;r.Radius=-1;}
                    else backend.AddWorldPacket(20,104,103,0,0,0,VulkanVoxelMaterials.Object(backend.WorldLayouts[20],places[c],Vector3D.Zero,0,0,null,default),null,1,512u);
                }
                backend.SetShadowCascades(Array.Empty<float>(),Array.Empty<float>());
                backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"merged voxel frame begins");backend.RequestReadback();backend.EndFrame();return backend.Readback(64,64);
            }
            byte[] perDraw=Frame(false);ulong runs=IndexedRuns(),draws=IndexedDraws();byte[] merged=Frame(true);
            Check(IndexedRuns()==runs+1&&IndexedDraws()==draws+3,$"three same-material cells merge into one indirect run ({IndexedRuns()-runs} runs, {IndexedDraws()-draws} draws)");
            Check(merged.SequenceEqual(perDraw),"the merged run draws the per-draw packets' exact pixels");
            for(int c=0;c<3;++c)backend.RemoveVoxelCell(3000+(ulong)c);RenderResident(commit:false);
            if(residentMode)
            {
                // A second material group (same arrays, each material sampling the next one's layers): cells of both
                // groups share one indirect draw, and match the per-draw packets with their own material sets.
                byte[] other=(byte[])constants.Clone();
                for(int material=0;material<3;++material)for(int level=0;level<3;++level)for(int role=0;role<6;++role)
                    Buffer.BlockCopy(BitConverter.GetBytes(((material+1)%3)*6+level*2+(role%2)),0,other,material*240+144+32*level+role*4,4);
                backend.SetVoxelMaterial(105,other,new ulong[]{100,101,102});
                NativeBackend.WorldRecipe second=null;second=backend.EnsureWorldRecipe(ref second,20,104,105,0,0,0,VoxelObjectConstants.Size(backend.WorldLayouts[20]));
                var groups=new[]{103UL,105UL,103UL};
                byte[] Mixed(bool resident)
                {
                    backend.BeginPacketCollection();
                    for(int c=0;c<3;++c)
                    {
                        if(resident){backend.CommitVoxelCell(3100+(ulong)c,new List<NativeVoxelPart>{new NativeVoxelPart{Recipe=(groups[c]==103?shared:second).NativeHandle,Layout=0}});
                            ref var r=ref backend.AddVoxelRecord();VulkanVoxels.FillRecord(ref r,3100+(ulong)c,places[c],Vector3D.Zero,0,0,null,default);r.Flags=512u;r.Cascades=0xFF;r.Radius=-1;}
                        else backend.AddWorldPacket(20,104,groups[c],0,0,0,VulkanVoxelMaterials.Object(backend.WorldLayouts[20],places[c],Vector3D.Zero,0,0,null,default),null,1,512u);
                    }
                    backend.SetShadowCascades(Array.Empty<float>(),Array.Empty<float>());
                    backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(projection),NativeBackend.MatrixValues(MatrixD.Invert(projection)));Check(backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"mixed-group frame begins");backend.RequestReadback();backend.EndFrame();return backend.Readback(64,64);
                }
                byte[] mixedPerDraw=Mixed(false);Check(!mixedPerDraw.SequenceEqual(perDraw),"the second material group changes the per-draw pixels");
                runs=IndexedRuns();draws=IndexedDraws();byte[] mixedResident=Mixed(true);
                Check(IndexedRuns()==runs+1&&IndexedDraws()==draws+3,$"cells of two material groups share one indirect draw ({IndexedRuns()-runs} draws, {IndexedDraws()-draws} parts)");
                Check(mixedResident.SequenceEqual(mixedPerDraw),"the bindless draw matches the per-draw material sets' exact pixels");
                // Quality switches: each tier installs its own bindless twins, and the bindless draw keeps matching that
                // tier's per-draw pixels; back at high, the first frame matches again.
                foreach(var quality in new[]{MyRenderQualityEnum.LOW,MyRenderQualityEnum.NORMAL,MyRenderQualityEnum.HIGH})
                {
                    backend.SetVoxelShaderQuality(quality);int tier=quality==MyRenderQualityEnum.LOW?0:quality==MyRenderQualityEnum.NORMAL?1:2;
                    Check(backend.VoxelIndexedStatus=="tier "+tier+" resident active","bindless twins install for tier "+tier+": "+backend.VoxelIndexedStatus);
                    if(NativeBackend.VoxelShadowResidentRequested)Check(backend.VoxelShadowStatus=="tier "+tier+" active","voxel shadow twins install for tier "+tier+": "+backend.VoxelShadowStatus);
                    byte[] tierPerDraw=Mixed(false);runs=IndexedRuns();draws=IndexedDraws();byte[] tierResident=Mixed(true);
                    Check(IndexedRuns()==runs+1&&IndexedDraws()==draws+3&&tierResident.SequenceEqual(tierPerDraw),$"tier {tier}: two material groups draw in one bindless call with the per-draw pixels ({IndexedRuns()-runs} draws)");
                    if(tier==2)Check(tierResident.SequenceEqual(mixedResident),"returning to high restores the first bindless frame's pixels");
                }
                for(int c=0;c<3;++c)backend.RemoveVoxelCell(3100+(ulong)c);RenderResident(commit:false);
            }
        }
        // Defined commits: stage B keeps or registers each part's recipe from its definition.
        Check(backend.VoxelDefinedCommitsAvailable,"defined voxel cell commits are available");
        byte[] RenderDefined(uint pipeline,ulong handle)
        {
            uint layout=pipeline==20?0u:1u;cellHandle=handle;
            backend.CommitVoxelCell(handle,new List<NativeVoxelDefinedPart>{new NativeVoxelDefinedPart{Layout=layout,Pipeline=pipeline,ObjectBytes=(uint)VoxelObjectConstants.Size(backend.WorldLayouts[pipeline]),Mesh=104,Color=103}});
            return RenderResident(pipeline,commit:false);
        }
        var definedAt=backend.GetVoxelCellStats();
        Check(RenderDefined(20,1000).SequenceEqual(single),"a defined single-material cell draws the packet path's exact pixels");
        var definedStats=backend.GetVoxelCellStats();Check(definedStats.RecipeCount==definedAt.RecipeCount+1&&definedStats.Draws==1&&definedStats.Stale==0,"a defined commit registers its part's recipe in stage B");
        Check(RenderDefined(20,1000).SequenceEqual(single),"recommitting an unchanged defined cell draws the same pixels");
        var reusedStats=backend.GetVoxelCellStats();Check(reusedStats.RecipeCount==definedStats.RecipeCount&&reusedStats.RecipesReused==definedStats.RecipesReused+1,"an unchanged definition keeps its live recipe");
        Check(RenderDefined(21,1000).SequenceEqual(Render(21)),"a changed definition draws the new recipe's pixels");
        Check(backend.GetVoxelCellStats().RecipeCount==reusedStats.RecipeCount+1,"a changed definition registers a new recipe");
        // The replaced recipe's mesh stays live, so only the cell can free it. Leaving it registered filled the 65536-slot
        // table after repeated voxel material rebuilds (Graphics menu, atlas eviction). Recipe stats are a snapshot taken at
        // a packet frame's world queue, before that frame's cell queue: each reading renders one warm packet frame.
        NativeRecipeStats Probe(){Render();return backend.GetRecipeStats();}
        Probe();var settled=Probe();
        for(int round=0;round<4;++round)RenderDefined(round%2==0?20u:21u,1000);
        var alternated=Probe();
        Check(alternated.Live==settled.Live&&alternated.Retired==settled.Retired+4,$"each changed definition retires the cell's previous recipe (live {settled.Live}->{alternated.Live}, retired {settled.Retired}->{alternated.Retired})");
        backend.RemoveVoxelCell(1000);RenderResident(commit:false);
        var removed=Probe();
        Check(removed.Live==alternated.Live-1&&removed.Retired==alternated.Retired+1,$"removing a defined cell retires its recipe (live {alternated.Live}->{removed.Live})");
        // Variable-rate voxel shading (SE_VULKAN_SHADING_RATE, off by default): each frame's lit scene picks the next frame's
        // rates. A permissive contrast limit coarsens tiles and changes voxel pixels a little; turning it off restores them.
        var rate=backend.GetShadingRateStats();
        Check(rate.Enabled==(Environment.GetEnvironmentVariable("SE_VULKAN_SHADING_RATE")=="1"&&rate.Supported!=0?1u:0u),"variable-rate shading follows its switch: supported "+rate.Supported+", texel "+rate.Texel);
        if(rate.Supported!=0)
        {
            // The three-material cell blends its layers across the triangle, so 2x2 shading shows as small steps.
            // Scaled across the view so whole tiles lie inside it (edge tiles keep full rate).
            var wide=MatrixD.CreateScale(8,8,1);backend.SetShadingRate(false);byte[] blended=Render(21,wide);backend.SetShadingRate(true,.99f);Render(21,wide);Render(21,wide);byte[] coarse=Render(21,wide);rate=backend.GetShadingRateStats();
            int changed=0;long error=0;for(int i=0;i<coarse.Length;++i)if(i%4!=3&&coarse[i]!=blended[i]){changed++;error+=Math.Abs(coarse[i]-blended[i]);}
            Console.WriteLine($"shading rate: tiles 1x1 {rate.Tiles1x1} 2x1 {rate.Tiles2x1} 1x2 {rate.Tiles1x2} 2x2 {rate.Tiles2x2}, attached {rate.AttachedFrames}, changed channels {changed}, mean error {(changed>0?(double)error/changed:0):F2}");
            Check(rate.AttachedFrames>=2&&rate.Tiles2x2>0,"a permissive contrast limit shades voxel tiles at 2x2");
            Check(changed>0&&(double)error/changed<24,"coarse voxel shading stays close to full-rate pixels");
            backend.SetShadingRate(false);Check(Render(21,wide).SequenceEqual(blended),"turning variable-rate shading off restores exact voxel pixels");
            backend.SetShadingRate(true,1e-6f);Render();Render();rate=backend.GetShadingRateStats();
            Check(rate.Tiles1x1>0,"a strict contrast limit keeps voxel edge tiles at full rate");
            backend.SetShadingRate(Environment.GetEnvironmentVariable("SE_VULKAN_SHADING_RATE")=="1",.05f);
        }
        MipDetailChecks.Run(backend,constants,101,102,projection,light,Check);
        backend.BeginUploads();backend.UploadVoxelMesh(104,new[]{V(-.3f,-.3f),V(.3f,-.3f),V(0,.3f)},indices);backend.EndUploads();byte[] mined=Render();Check(mined.Where((v,i)=>v!=single[i]).Count()>100,"replacement cell geometry removes mined surface pixels");
        for(int material=0;material<3;++material)Floats(material*240+128,1,0,0);backend.SetVoxelMaterial(103,constants,new ulong[]{100,101,102});backend.BeginUploads();backend.UploadVoxelMesh(104,new[]{V(-4,-4),V(4,-4),V(0,4)},indices);backend.EndUploads();var previousProjection=projection;projection=MatrixD.CreatePerspectiveFieldOfView(Math.PI/2,1,.1,1000000);projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;MatrixD farObject=MatrixD.CreateScale(5000)*MatrixD.CreateTranslation(0,0,-40000);var flat=Render(world:farObject);var sphere=Render(world:farObject,spherize:2000,spherizeCenter:new Vector3D(0,0,-50000));Check(flat.Where((v,i)=>v!=sphere[i]).Count()>5,"stock distant planet spherization changes rasterized geometry");projection=previousProjection;
        var fake=new Clipmap();var meshCountsAtHandoff=new List<ulong>();using var scene=new VulkanVoxels(backend,beforeResourceChange:()=>meshCountsAtHandoff.Add(backend.GetVoxelStats().Meshes));Check(scene.Process(new MyRenderMessageVoxelCreate{Id=5,Clipmap=fake,WorldMatrix=MatrixD.Identity,Size=new Vector3I(32),RenderFlags=RenderFlags.Visible}),"voxel actor binds game LOD controller");scene.FlushMessages();
        scene.Materials.Update(new[]{new MyRenderVoxelMaterialData{TextureSets=new MyRenderVoxelMaterialData.TextureSet[3]}},true);backend.BeginUploads();ulong fallback=scene.Materials.Get(new MyVoxelMaterialTriple(0,-1,-1));backend.EndUploads();Check(fallback!=0&&scene.Materials.ResidentGroups==1,"intentional empty voxel texture roles use exact stock generated patterns");scene.Materials.ClearResident();Check(scene.Materials.ResidentBytes==0,"voxel atlas and generated pattern residency clears");
        var definitions=Enumerable.Range(0,22).Select(_=>new MyRenderVoxelMaterialData{TextureSets=new MyRenderVoxelMaterialData.TextureSet[3],Foliage=new MyRenderFoliageData{Density=8,Entries=new[]{new MyRenderFoliageData.FoliageEntry{Size=new Vector2(.5f,1)}}}}).ToArray();scene.Materials.Update(definitions,true);var callerFoliage=definitions[0].Foliage.Value;callerFoliage.Entries[0].Size=Vector2.Zero;scene.Materials.TryGetFoliage(0,out var ownedFoliage);Check(ownedFoliage.Entries[0].Size==new Vector2(.5f,1),"foliage entries are copied before pooled caller reuse");
        var visibleTriples=Enumerable.Range(0,22).Select(i=>new MyVoxelMaterialTriple(i,-1,-1)).ToArray();
        foreach(var (quality,size) in new[]{(MyTextureQuality.HIGH,2048),(MyTextureQuality.MEDIUM,1024),(MyTextureQuality.LOW,512)})
        {
            backend.BeginUploads();scene.Materials.SetQuality(quality);scene.Materials.BeginFrame();
            scene.Materials.Prepare(visibleTriples);backend.EndUploads();
            Check(scene.Materials.AtlasStatus==$"{size}px:1"&&scene.Materials.ResidentBytes==(long)size*size*16,$"{quality} builds the requested atlas and shares the repeated layers");
        }
        Check(scene.Materials.Get(visibleTriples[0])==scene.Materials.Get(visibleTriples[21]),"visible material subsets share a single native atlas group");scene.Materials.ClearResident();
        scene.Materials.BeginFrame();backend.BeginUploads();scene.Materials.Prepare(Enumerable.Range(0,22).Select(i=>new MyVoxelMaterialTriple(i,-1,-1)));backend.EndUploads();
        var lookupTriple=new MyVoxelMaterialTriple(0,-1,-1);ulong cachedGroup=scene.Materials.Get(lookupTriple);
        Check(scene.Materials.ResolvedCount==1 && Enumerable.Range(0,100).All(_=>scene.Materials.Get(lookupTriple)==cachedGroup),"warm voxel triple resolutions retain the same atlas resource");
        scene.Materials.LookupCacheEnabled=false;Check(scene.Materials.Get(lookupTriple)==cachedGroup,"cached and legacy atlas selection return the same group");scene.Materials.LookupCacheEnabled=true;
        var flybyTriple=new MyVoxelMaterialTriple(21,0,-1);
        ulong atlasBatches=backend.GetWorkStats().UploadBatches;
        scene.Materials.BeginFrame();backend.BeginUploads();
        scene.Materials.Prepare(new[]{flybyTriple,lookupTriple});
        ulong flybyGroup=scene.Materials.Get(flybyTriple);backend.EndUploads();
        Check(flybyGroup==cachedGroup&&scene.Materials.AtlasStatus=="512px:1"&&backend.GetWorkStats().UploadBatches==atlasBatches,"changing the visible subset and material combinations reuses the resident atlas without uploads");
        var replacement=definitions[1];replacement.Index=0;scene.Materials.Update(new[]{replacement},false);
        Check(scene.Materials.ResolvedCount==0 && scene.Materials.ResidentGroups==0,"material replacement invalidates cached atlas resolutions before resource reuse");
        backend.BeginUploads();scene.Materials.Prepare(Enumerable.Range(0,22).Select(i=>new MyVoxelMaterialTriple(i,-1,-1)));backend.EndUploads();
        Check(scene.Materials.Get(lookupTriple)!=cachedGroup && scene.Materials.AtlasStatus=="512px:1","replacement resolves a new atlas without changing its tier");
        scene.Materials.ClearResident();Check(scene.Materials.ResolvedCount==0 && scene.Materials.ResidentBytes==0,"voxel unload clears lookup references and residency");
        long geometryBaseline=VoxelGeometry.LiveCount;
        meshCountsAtHandoff.Clear();int notified=0;fake.Actor.CellChange+=(_,_,_)=>notified++;fake.Actor.BeginBatch(MyVoxelActorTransitionMode.Immediate);var cell=fake.Actor.CreateCell(Vector3D.Zero,0);cell.SetVisible(true);Check(!cell.Visible,"visibility remains staged before batch commit");
        var list=new MyList<MyVertexFormatVoxelSingleData>();foreach(var v in vertices)list.Add(v);ushort[] input={0,1,2};var processor=fake.VoxelRenderDataProcessorProvider.GetRenderDataProcessor(3,3,1);fixed(ushort* p=input)processor.AddPart(list,p,3,new MyVoxelMaterialTriple(0,-1,-1));var data=new MyVoxelRenderCellData();processor.GetDataAndDispose(ref data);
        Check(data.VertexCount==3&&data.IndexCount==3,"worker processor returns owned packed cell data");IMyVoxelUpdateBatch batch=null;cell.UpdateMesh(ref data,ref batch);Check(data.Vertices==null&&data.Indices==null,"cell takes ownership and disposes native mesher buffers");batch.Commit();Check(scene.MeshUpdates==0,"cell mesh replacement waits for actor batch");fake.Actor.EndBatch(true);scene.FlushMessages();Check(cell.Visible&&notified==1&&scene.MeshUpdates==1,"atomic batch applies mesh and visibility notifications");
        fake.Actor.BeginBatch();fake.Actor.DeleteCell(cell,true);Check(cell.Visible,"old LOD cell remains visible until replacement commit");fake.Actor.EndBatch(false);scene.FlushMessages();Check(!cell.Visible&&notified==2&&scene.CellCount==0,"cell deletion retires GPU geometry and reports hidden state");
        Check(meshCountsAtHandoff.SequenceEqual(new ulong[]{1,2}),"voxel upload and deletion both cross the launch boundary before mutating native meshes");
        Check(backend.VoxelDeferredMeshesAvailable&&scene.DeferredFlushes>0&&scene.HeldGeometry==0&&backend.VoxelMeshesApplied(false)>0,"deferred mesh batches apply at once with no recording in flight and release their geometry");
        {
            // Ray scene: rock cells become voxel meshes in Anomaly's RayScene layout.
            var eye=new Vector3D(100,0,0);ulong revisionOf(object[] mesh)=>(ulong)(int)mesh[0];
            List<VulkanVoxels.RayCell> Rays(Vector3D from,bool wanted=true){var r=new List<VulkanVoxels.RayCell>();scene.CollectRayScene(from,256,wanted,r);return r;}
            void Fill(IMyVoxelActorCell target,params MyVoxelMaterialTriple[] triples)
            {
                var source=fake.VoxelRenderDataProcessorProvider.GetRenderDataProcessor(3*triples.Length,3*triples.Length,triples.Length);
                foreach(var triple in triples){var part=new MyList<MyVertexFormatVoxelSingleData>();for(uint k=0;k<3;k++){var v=vertices[k];v.Material=new Byte4{PackedValue=k<<24};part.Add(v);}fixed(ushort* p=input)source.AddPart(part,p,3,triple);}
                var filled=new MyVoxelRenderCellData();source.GetDataAndDispose(ref filled);IMyVoxelUpdateBatch update=null;target.UpdateMesh(ref filled,ref update);update.Commit();
            }
            fake.Actor.BeginBatch();var near=fake.Actor.CreateCell(new Vector3D(10,0,0),2);Fill(near,new MyVoxelMaterialTriple(0,-1,-1),new MyVoxelMaterialTriple(1,2,-1));near.SetVisible(true);
            var coarse=fake.Actor.CreateCell(new Vector3D(10,0,0),3);Fill(coarse,new MyVoxelMaterialTriple(0,-1,-1));fake.Actor.EndBatch(true);
            Check(Rays(eye,false).Count==0,"rock is not collected without a reader");var rayRows=Rays(eye);
            Check(rayRows.Count==1&&rayRows[0].Actor==5,"only the visible rock cell is ray geometry, under its voxel actor");
            var world=rayRows[0].World;Check(world.M11==4&&world.M22==4&&world.M41==10,"a rock cell carries its detail scale and world offset");
            var rock=rayRows[0].Mesh;var rockVertices=(float[])rock[1];var rockIndices=(int[])rock[2];var rockParts=(object[][])rock[3];
            Check((bool)rock[4]&&rockVertices.Length==6*16&&rockIndices.SequenceEqual(new[]{0,1,2,3,4,5})&&(int)rockParts[1][0]==3&&(int)rockParts[1][1]==3,"material parts share one voxel mesh with their own index ranges");
            Check(rockVertices[0]==vertices[0].Position.X&&rockVertices[6]==1&&rockVertices[7]==0&&rockVertices[16+6]==0&&rockVertices[16+7]==1&&rockVertices[32+6]==0&&rockVertices[32+7]==0,"vertices keep their position and blend weights");
            var rockVariants=rayRows[0].Variants;
            Check(rockVariants.Length==2&&rockVariants.All(v=>{var slots=(object[])((object[])v)[2];return slots.Length==24&&Enumerable.Range(0,6).All(g=>slots[g*4]!=null&&slots[g*4+1]!=null&&slots[g*4+2]!=null);}),"every rock texture slot is filled, with the stock fill-in where a set has none");
            var again=Rays(eye);Check(ReferenceEquals(again[0].Mesh,rock)&&ReferenceEquals(again[0].Variants,rockVariants),"an unchanged rock cell reuses its records");
            fake.Actor.BeginBatch();Fill(near,new MyVoxelMaterialTriple(0,-1,-1));fake.Actor.EndBatch(false);var dug=Rays(eye);
            Check(revisionOf(dug[0].Mesh)!=revisionOf(rock)&&((float[])dug[0].Mesh[1]).Length==3*16,"mined rock gets a new mesh revision");
            Check(Rays(new Vector3D(400,0,0)).Count==0,"rock beyond the ray range is left out");
            fake.Actor.BeginBatch();fake.Actor.DeleteCell(near);fake.Actor.DeleteCell(coarse);fake.Actor.EndBatch(false);scene.FlushMessages();
            Check(Rays(eye).Count==0,"a deleted rock cell leaves the ray scene");scene.Materials.ClearResident();meshCountsAtHandoff.Clear();
        }
        if(VulkanVoxels.BatchEnabled){
            // A cell meshed and deleted before the flush never reaches native code.
            meshCountsAtHandoff.Clear();long cancelled=scene.CancelledUploads,flushes=scene.BatchedFlushes;fake.Actor.BeginBatch();var brief=fake.Actor.CreateCell(Vector3D.Zero,0);
            var briefProcessor=fake.VoxelRenderDataProcessorProvider.GetRenderDataProcessor(3,3,1);fixed(ushort* p=input)briefProcessor.AddPart(list,p,3,new MyVoxelMaterialTriple(0,-1,-1));var briefData=new MyVoxelRenderCellData();briefProcessor.GetDataAndDispose(ref briefData);
            IMyVoxelUpdateBatch briefBatch=null;brief.UpdateMesh(ref briefData,ref briefBatch);briefBatch.Commit();fake.Actor.EndBatch(true);fake.Actor.BeginBatch();fake.Actor.DeleteCell(brief);fake.Actor.EndBatch(false);scene.FlushMessages();
            Check(scene.CancelledUploads==cancelled+1&&scene.BatchedFlushes==flushes&&meshCountsAtHandoff.Count==0&&backend.GetVoxelStats().Meshes==1,"a part uploaded and deleted before the flush never reaches native code");
        }
        {
            // Multi-material cells: each part gets its own vertices in first-use order, with the parallel repack
            // (several cells in one batch) or without it (SE_VULKAN_VOXEL_PARALLEL_REPACK=0).
            var sourceA=new MyList<MyVertexFormatVoxelSingleData>();for(int k=0;k<6;k++)sourceA.Add(V(k*.1f,-1,k%3));var sourceB=new MyList<MyVertexFormatVoxelSingleData>();for(int k=0;k<5;k++)sourceB.Add(V(-k*.1f,1,k%3));
            ushort[] partA={4,1,1,4,5,2},partB={0,3,3};var expected=new List<(MyVertexFormatVoxelSingleData[] V,uint[] I)[]>();var multiCells=new List<object>();
            fake.Actor.BeginBatch();IMyVoxelUpdateBatch multiBatch=null;
            for(int c=0;c<4;c++)
            {
                var multiCell=fake.Actor.CreateCell(new Vector3D(c*10,0,0),0);var mp=fake.VoxelRenderDataProcessorProvider.GetRenderDataProcessor(11,9,2);
                fixed(ushort* pa=partA)mp.AddPart(sourceA,pa,6,new MyVoxelMaterialTriple(0,-1,-1));fixed(ushort* pb=partB)mp.AddPart(sourceB,pb,3,new MyVoxelMaterialTriple(1,-1,-1));
                var md=new MyVoxelRenderCellData();mp.GetDataAndDispose(ref md);
                var allV=new MyVertexFormatVoxelSingleData[md.VertexCount];var allI=new uint[md.IndexCount];fixed(MyVertexFormatVoxelSingleData* pv=allV)Buffer.MemoryCopy((void*)md.Vertices.Ptr,pv,allV.Length*24L,allV.Length*24L);fixed(uint* pi=allI)Buffer.MemoryCopy((void*)md.Indices.Ptr,pi,allI.Length*4L,allI.Length*4L);
                var parts=md.Parts.Select(part=>{var map=new Dictionary<uint,uint>();var packedV=new List<MyVertexFormatVoxelSingleData>();var own=new uint[part.IndexCount];
                    for(int i=0;i<own.Length;i++){uint o=allI[part.StartIndex+i];if(!map.TryGetValue(o,out uint m)){m=(uint)packedV.Count;map.Add(o,m);packedV.Add(allV[o]);}own[i]=m;}return (packedV.ToArray(),own);}).ToArray();
                expected.Add(parts);multiCells.Add(multiCell);multiCell.UpdateMesh(ref md,ref multiBatch);
            }
            multiBatch.Commit();fake.Actor.EndBatch(true);scene.FlushMessages();
            bool same=true;for(int c=0;c<multiCells.Count;c++)
            {
                var uploaded=(System.Collections.IList)multiCells[c].GetType().GetField("Parts")!.GetValue(multiCells[c])!;same&=uploaded.Count==2;
                for(int k=0;k<uploaded.Count&&same;k++){var part=uploaded[k]!;var geometry=(VoxelGeometry)part.GetType().GetField("Geometry")!.GetValue(part)!;var pv=geometry.CopyVertices();var pi=geometry.CopyIndices();
                    same&=pi.SequenceEqual(expected[c][k].I)&&pv.Length==expected[c][k].V.Length&&pv.Select(v=>v.Position).SequenceEqual(expected[c][k].V.Select(v=>v.Position));}
            }
            Check(same,"multi-material cells repack each part to its own vertices in first-use order ("+(VulkanVoxels.ParallelRepackEnabled?"parallel":"owner thread")+")");
            fake.Actor.BeginBatch();foreach(IMyVoxelActorCell mc in multiCells)fake.Actor.DeleteCell(mc);fake.Actor.EndBatch(false);scene.FlushMessages();
        }
        scene.Update(MatrixD.Identity,null,100,false);Check(fake.Updates==1,"owner thread pumps API-neutral LOD controller");scene.Process(new MyRenderMessageRemoveRenderObject{ID=5});scene.FlushMessages();Check(fake.Unloaded&&scene.ActorCount==0,"voxel actor removal unloads clipmap");
        Check(VoxelGeometry.LiveCount==geometryBaseline,"every cell's native geometry is freed when its part retires or its actor unloads ("+(VoxelGeometry.LiveCount-geometryBaseline)+" left)");
        backend.BeginPacketCollection();backend.RemoveResource(3,104);backend.RemoveResource(6,103);foreach(ulong id in new ulong[]{100,101,102})backend.RemoveResource(5,id);foreach(ulong id in new ulong[]{110,111,112})backend.RemoveResource(0,id);backend.BeginFrame(projection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black);backend.EndFrame();
        var stats=backend.GetStats();Check(stats.ValidationEnabled!=0,"Khronos validation is enabled");Check(stats.ValidationErrors==0,"zero core/synchronization validation errors");Check(stats.Meshes==0&&stats.Textures==1,"unload returns resources to native fallback baseline");
        File.WriteAllText(Path.Combine(output,"result.json"),JsonSerializer.Serialize(new{Checks=checks,ValidationErrors=stats.ValidationErrors,Frames=stats.SubmittedFrames,WorldDraws=backend.GetWorkStats().WorldDraws,UploadBatches=backend.GetWorkStats().UploadBatches},new JsonSerializerOptions{WriteIndented=true}));return 0;
    }
    class Clipmap:IMyLodController
    {
        public IEnumerable<IMyVoxelActorCell> Cells=>Array.Empty<IMyVoxelActorCell>();public IMyVoxelActor Actor{get;private set;}public Vector3I Size=>new(32);public IMyVoxelRenderDataProcessorProvider VoxelRenderDataProcessorProvider{get;set;}public float? SpherizeRadius=>null;public Vector3D SpherizePosition=>Vector3D.Zero;public bool DoVisibilityUpdates{get;set;}public event Action<IMyLodController> Loaded;public bool Unloaded;public int Updates;
        public void BindToActor(IMyVoxelActor a){Actor=a;}public void Unload(){Unloaded=true;}public void Update(ref MatrixD v,BoundingFrustumD f,float far,bool smooth){Updates++;Loaded?.Invoke(this);}public void InvalidateRange(Vector3I min,Vector3I max){}public void InvalidateAll(){}public void DebugDraw(ref MatrixD m){}
    }
}

