using System.Reflection;
using ClientPlugin.Rendering.Scene;
using VRage.Library.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

partial class Program
{
    // Audit P3 step 3: the Vulkan RayScene v1 producer fills frames that SE-RT's own Core SceneAssembler accepts.
    static int RaySceneRegression(VulkanScene scene,string content,Action<bool,string> check)
    {
        int checks=0;void Check(bool ok,string text){check(ok,text);checks++;}
        var sert=Assembly.LoadFrom(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../../SE-RT/ClientPlugin/bin/Release/net10.0/SERT.dll")));
        var assembler=sert.GetType("SERT.Core.SceneAssembler",true)!;
        object Build(object[] frame)=>assembler.GetMethod("Build")!.Invoke(null,new object[]{frame})!;
        ulong Signature(object[] frame)=>(ulong)assembler.GetMethod("Signature")!.Invoke(null,new object[]{frame})!;
        void Refresh(object geometry,object[] frame)=>assembler.GetMethod("Refresh")!.Invoke(null,new object[]{geometry,frame});
        T Field<T>(object o,string n)=>(T)o.GetType().GetField(n)!.GetValue(o)!;
        int IndexOf(object geometry,uint actor){var rows=Field<Array>(geometry,"Instances");for(int i=0;i<rows.Length;i++)if(Field<uint>(rows.GetValue(i)!,"Identity")==actor)return i;return -1;}
        var capture=typeof(VulkanScene).GetMethod("CollectRayScene",BindingFlags.Instance|BindingFlags.NonPublic)!;
        // Every mesh at once; the workers have their own checks below.
        VulkanScene.RayInlineVertices=long.MaxValue;
        // A distant camera proves the double-precision camera-relative transforms SE-RT expects.
        var camera=new Vector3D(1e6,-2e5,3e5);scene.SetCamera(camera,MyTimeSpan.Zero,1f/60);scene.LatchFrame(); // the capture reads the latched (Build) view
        string armor=Path.Combine(content,"Models/Cubes/large/ArmorCenter.mwm"),shelf=Path.Combine(content,"Models/Cubes/Large/Shelf_1.mwm");
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=9001,Model=armor,DebugName="ray armor",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,0,-5)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=9002,Model=shelf,DebugName="ray shelf",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(3,0,-6)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=9003,Model=armor,DebugName="ray far",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,0,-400)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        scene.Process(new MyRenderMessageCreateRenderLight{ID=9010,DebugName="ray spot"});
        var layout=new MyLightLayout{Range=20,Color=new Vector3(1,.5f,.25f),Falloff=1,DiffuseFactor=1,GlossFactor=.5f};
        scene.Process(new MyRenderMessageUpdateRenderLight{Data=new UpdateRenderLightData{ID=9010,Position=camera+new Vector3D(0,2,0),SpotLightOn=true,SpotIntensity=1,
            SpotLight=new MySpotLightLayout{Direction=Vector3.Forward,Up=Vector3.Up,ApertureCos=.8f,Light=layout}}});
        // The capture is Build work: it reads the actor frames, so each capture first runs the scene update and latch.
        object[] Capture(){scene.UpdateScene();scene.LatchFrame();scene.BeginBuild();return (object[])capture.Invoke(scene,null)!;}
        object[] Frame(object[] c,uint index)=>new object[]{1,1,index,c[5],c[0],c[1],c[2],null!,new[]{64,64},new float[12],new float[16],new float[16],Array.Empty<object[]>(),c[3],c[4],null!};
        var first=Capture();var meshes=(object[][])first[0];var instances=(object[][])first[1];var lights=(float[])first[2];
        var ours=instances.Where(i=>(uint)i[0]>=9001&&(uint)i[0]<=9003).ToArray();
        Check(ours.Length==2&&ours.All(i=>(uint)i[0]!=9003),"actors within 256 m are captured and the 400 m actor is excluded");
        var armorRow=ours.Single(i=>(uint)i[0]==9001);var world=(float[])armorRow[2];var box=(float[])armorRow[4];
        Check(Math.Abs(world[12])<1e-4&&Math.Abs(world[13])<1e-4&&Math.Abs(world[14]+5)<1e-4&&Math.Abs((box[2]+box[5])/2+5)<.01f,"instances are camera-relative (row-major translation and bounds) at a 1e6 m camera");
        var armorMesh=meshes[(int)armorRow[1]];var verts=(float[])armorMesh[1];var indices=(int[])armorMesh[2];var parts=(object[][])armorMesh[3];
        Check(verts.Length%16==0&&parts.All(p=>(int)p[0]+(int)p[1]<=indices.Length&&(int)p[1]%3==0)&&(bool)armorMesh[4]==false,"mesh records carry 16-float vertices and in-range part index ranges");
        int spot=Enumerable.Range(0,lights.Length/16).Single(i=>BitConverter.ToUInt32(BitConverter.GetBytes(lights[i*16+13]),0)==9010);
        Check(lights[spot*16+12]==1&&Math.Abs(lights[spot*16+11]-.8f)<1e-6&&Math.Abs(lights[spot*16+1]-2)<1e-4&&lights[spot*16+3]==20&&lights[spot*16+4]==1,"spotlight packs kind, cone, camera-relative position, range and colour");

        // SE-RT's own assembler builds BLAS/TLAS from the Vulkan frame.
        var frame=Frame(first,1);var geometry=Build(frame);
        int expectedTriangles=ours.Sum(i=>((object[][])meshes[(int)i[1]][3]).Sum(p=>(int)p[1])/3);
        var triangles=Field<Array>(geometry,"Triangles");var built=Field<Array>(geometry,"Instances");var materials=Field<Array>(geometry,"Materials");var nodes=Field<Array>(geometry,"Nodes");
        int ourMaterials=ours.Sum(i=>((object[])i[3]).Length),allMaterials=instances.Sum(i=>((object[])i[3]).Length);
        Console.WriteLine("RAYSCENE meshes="+meshes.Length+" instances="+instances.Length+" triangles="+triangles.Length+" materials="+materials.Length+" nodes="+nodes.Length);
        Check(built.Length==instances.Length&&materials.Length==allMaterials&&triangles.Length>=expectedTriangles&&nodes.Length>0&&Field<uint>(geometry,"TlasRoot")<nodes.Length,"SE-RT SceneAssembler builds the Vulkan frame: every instance, material and triangle with a TLAS");

        // Stable topology and boxed texture identities: an unchanged recapture refreshes without material churn.
        var again=Frame(Capture(),2);ulong signature=Signature(frame);
        Check(Signature(again)==signature,"an unchanged recapture keeps SE-RT's topology signature");
        uint Revision(int i)=>Field<uint>(materials.GetValue(i)!,"Revision");
        var revisions=Enumerable.Range(0,materials.Length).Select(Revision).ToArray();Refresh(geometry,again);materials=Field<Array>(geometry,"Materials");
        Check(Enumerable.Range(0,materials.Length).All(i=>Revision(i)==revisions[i]),"refreshing an unchanged frame keeps every material revision (texture objects compare by reference)");

        // Moving an actor refreshes its world transform without a rebuild.
        var move=new MyRenderMessageUpdateRenderObject{ID=9001};move.Data.WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(1,0,-5));move.Data.HasWorldMatrix=true;scene.Process(move);
        var moved=Frame(Capture(),3);Check(Signature(moved)==signature,"moving an actor keeps the topology signature");
        Refresh(geometry,moved);var instanceRows=Field<Array>(geometry,"Instances");
        int at=IndexOf(geometry,9001);var refreshedWorld=Field<System.Numerics.Matrix4x4>(instanceRows.GetValue(at)!,"World");
        Check(Math.Abs(refreshedWorld.M41-1)<1e-4&&Math.Abs(refreshedWorld.M43+5)<1e-4,"Refresh carries the moved camera-relative transform");

        // A per-material colour override reaches the refreshed material.
        var armorPart=(string)((object[])((object[])((object[])armorRow[3])[0])[0])[3];
        scene.Process(new MyRenderMessageUpdateColorEmissivity{ID=9001,MaterialName=VRage.Utils.MyStringId.GetOrCompute(armorPart),DiffuseColor=Color.Red,Emissivity=3});
        var tinted=Frame(Capture(),4);var tintedRow=((object[][])tinted[5]).Single(i=>(uint)i[0]==9001);var multiplier=(float[])((object[])((object[])tintedRow[3])[0])[1];
        Check(multiplier[0]==1&&multiplier[1]==0&&multiplier[3]==3,"material colour and emissivity overrides reach the variant multiplier");
        Refresh(geometry,tinted);materials=Field<Array>(geometry,"Materials");var baseIndex=(int)Field<uint>(instanceRows.GetValue(at)!,"MaterialBase");
        var emission=Field<System.Numerics.Vector3>(materials.GetValue(baseIndex)!,"Emission");
        Check(Math.Abs(emission.X-3)<1e-6&&Revision(baseIndex)!=revisions[baseIndex],"Refresh applies the override and bumps that material's revision");
        // Cube-instanced cells (all grid armor): one known instance over a mesh baked from every live cube; dithered cubes are left out.
        scene.Process(new MyRenderMessageCreateRenderEntity{ID=9020,Model=armor,DebugName="ray cell",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,0,-20)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        scene.Process(new MyRenderMessageCreateRenderInstanceBuffer{ID=9021,Type=MyRenderInstanceBufferType.Cube});
        var cubes=new List<VRage.MyCubeInstanceData>();
        for(int c=0;c<5;c++){var cube=new VRage.MyCubeInstanceData{LocalMatrix=Matrix.CreateTranslation(c*2.5f,0,0)};cube.ColorMaskHSV=c==4?new Vector4(0,0,0,1):new Vector4(c%2==0?.125f:.5f,.25f,-.25f,0);cubes.Add(cube);}
        scene.Process(new MyRenderMessageUpdateRenderCubeInstanceBuffer{ID=9021,InstanceData=cubes,Capacity=cubes.Count});
        scene.Process(new MyRenderMessageSetInstanceBuffer{ID=9020,InstanceBufferId=9021,InstanceCount=cubes.Count,LocalAabb=new BoundingBox(new Vector3(-2,-2,-2),new Vector3(12,2,2))});
        var cellCapture=Capture();var cellMeshes=(object[][])cellCapture[0];var cellRow=((object[][])cellCapture[1]).Single(i=>(uint)i[0]==9020);
        Check((int)cellRow[1]>=0,"a cube-instanced cell is captured as known geometry");
        var cellMesh=cellMeshes[(int)cellRow[1]];var cellVerts=(float[])cellMesh[1];var cellIndices=(int[])cellMesh[2];
        int armorTriangles=parts.Sum(p=>(int)p[1])/3;
        Console.WriteLine("RAYSCENE cell triangles="+cellIndices.Length/3+" armor triangles="+armorTriangles);
        var cellParts=((object[])cellRow[3]).Cast<object[]>().ToArray();var paints=cellParts.Select(p=>(float[])p[7]).ToArray();int next=0;
        Check(cellParts.Length%2==0&&paints.All(p=>p.Length==3&&p[1]==.25f&&p[2]==-.25f)&&paints.Count(p=>p[0]==.125f)==cellParts.Length/2&&paints.Count(p=>p[0]==.5f)==cellParts.Length/2&&
            cellParts.All(p=>{var part=(object[])p[0];bool follows=(int)part[0]==next;next+=(int)part[1];return follows;})&&next==cellIndices.Length,"a cell has one part per paint, together covering every triangle once");
        Check(cellIndices.Length/3==4*armorTriangles,"the cell mesh holds the four live cubes and leaves out the dithered one");
        float minX=float.MaxValue,maxX=float.MinValue;for(int v=0;v<cellVerts.Length;v+=16){minX=Math.Min(minX,cellVerts[v]);maxX=Math.Max(maxX,cellVerts[v]);}
        float armorMin=float.MaxValue,armorMax=float.MinValue;for(int v=0;v<verts.Length;v+=16){armorMin=Math.Min(armorMin,verts[v]);armorMax=Math.Max(armorMax,verts[v]);}
        Check(Math.Abs(minX-armorMin)<1e-3&&Math.Abs(maxX-(armorMax+7.5f))<1e-3,"baked cubes sit at their instance translations in the cell's space");
        var cellGeometry=Build(Frame(cellCapture,5));var cellInstances=Field<Array>(cellGeometry,"Instances");
        int cellAt=IndexOf(cellGeometry,9020);
        Check(cellAt>=0&&Field<uint>(cellInstances.GetValue(cellAt)!,"Root")!=uint.MaxValue,"SE-RT builds a BLAS for the cell instead of an unknown coverage box");
        var cellAgain=Capture();Check(ReferenceEquals(((object[][])cellAgain[0])[(int)((object[][])cellAgain[1]).Single(i=>(uint)i[0]==9020)[1]],cellMesh),"an unchanged cell reuses its baked mesh");
        // Armor patterns run on across blocks: the stock shader shifts the texture of models with bones by each cube's own offset.
        string side=Path.Combine(content,"Models/Cubes/large/armor/ArmorSide.mwm");if(!File.Exists(side))side=Directory.GetFiles(Path.Combine(content,"Models/Cubes/Large/Armor"),"*.mwm").First(f=>!f.Contains("LOD",StringComparison.OrdinalIgnoreCase)&&HasBones(f));
        bool HasBones(string file){var importer=new VRageRender.Import.MyModelImporter();importer.ImportData(file,new[]{"BlendWeights"});return importer.GetTagData().TryGetValue("BlendWeights",out var weights)&&((Array)weights).Length!=0;}
        Check(HasBones(side)&&!HasBones(armor),"the texture shift check uses one model with bones and one without");
        var offsets=new[]{(new Vector4UByte(0,0,4,4),0f,0f),(new Vector4UByte(1,2,4,4),.25f,.5f),(new Vector4UByte(1,0,2,1),.5f,0f),(new Vector4UByte(3,1,4,2),.75f,.5f)};
        float[][] Shifted(uint id,string model)
        {
            var row=new List<VRage.MyCubeInstanceData>();
            foreach(var (offset,_,_) in offsets){var cube=new VRage.MyCubeInstanceData{LocalMatrix=Matrix.CreateTranslation(row.Count*2.5f,0,0)};cube.ResetBones();cube.SetTextureOffset(offset);row.Add(cube);}
            scene.Process(new MyRenderMessageCreateRenderEntity{ID=id,Model=model,DebugName="ray pattern",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,4,-3)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
            scene.Process(new MyRenderMessageCreateRenderInstanceBuffer{ID=id+1,Type=MyRenderInstanceBufferType.Cube});
            scene.Process(new MyRenderMessageUpdateRenderCubeInstanceBuffer{ID=id+1,InstanceData=row,Capacity=row.Count});
            scene.Process(new MyRenderMessageSetInstanceBuffer{ID=id,InstanceBufferId=id+1,InstanceCount=row.Count,LocalAabb=new BoundingBox(new Vector3(-2,-2,-2),new Vector3(12,2,2))});
            var c=Capture();var v=(float[])((object[][])c[0])[(int)((object[][])c[1]).Single(i=>(uint)i[0]==id)[1]][1];int stride=v.Length/offsets.Length;
            foreach(uint gone in new[]{id,id+1})scene.Process(new MyRenderMessageRemoveRenderObject{ID=gone});
            return Enumerable.Range(0,offsets.Length).Select(k=>{float u=v[k*stride+6]-v[6],w=v[k*stride+7]-v[7];for(int i=0;i<stride;i+=16)if(Math.Abs(v[k*stride+i+6]-v[i+6]-u)>1e-3||Math.Abs(v[k*stride+i+7]-v[i+7]-w)>1e-3)return new[]{float.NaN,float.NaN};return new[]{u,w};}).ToArray();
        }
        var shifts=Shifted(9040,side);Console.WriteLine("RAYSCENE texture shifts "+Path.GetFileName(side)+": "+string.Join(" ",shifts.Select(s=>"("+s[0]+","+s[1]+")")));
        Check(shifts.Select((s,k)=>Math.Abs(s[0]-offsets[k].Item2)<1e-3&&Math.Abs(s[1]-offsets[k].Item3)<1e-3).All(ok=>ok),"baked cubes carry the texture shift the raster shader applies");
        Check(Shifted(9042,armor).All(s=>s[0]==0&&s[1]==0),"a model without bones is not shifted, as in the raster");
        // Damage bends armor through the cube's bones, in place: same buffer, same cubes. The game's own ComputeBoneOffset is the reference.
        {
            var bentModel=((System.Collections.IDictionary)typeof(VulkanScene).GetField("actors",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(scene)!);
            var spin=Matrix.CreateWorld(new Vector3(2.5f,0,0),Vector3.Right,Vector3.Up);
            VRage.MyCubeInstanceData Cube(Matrix local,bool bent){var cube=new VRage.MyCubeInstanceData{LocalMatrix=local};cube.ResetBones();cube.BoneRange=2.5f;cube.SetTextureOffset(new Vector4UByte(1,2,4,4));
                if(bent){for(int b=0;b<9;b++)cube[b]=new Vector3UByte((byte)(128+b*9),(byte)(128-b*7),(byte)(100+b*5));cube.EnableSkinning=true;}return cube;}
            void Update(bool bent)=>scene.Process(new MyRenderMessageUpdateRenderCubeInstanceBuffer{ID=9051,InstanceData=new List<VRage.MyCubeInstanceData>{Cube(Matrix.Identity,bent),Cube(spin,bent),Cube(Matrix.CreateTranslation(5,0,0),false)},Capacity=3});
            scene.Process(new MyRenderMessageCreateRenderEntity{ID=9050,Model=side,DebugName="ray damage",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,4,-3)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
            scene.Process(new MyRenderMessageCreateRenderInstanceBuffer{ID=9051,Type=MyRenderInstanceBufferType.Cube});Update(false);
            scene.Process(new MyRenderMessageSetInstanceBuffer{ID=9050,InstanceBufferId=9051,InstanceCount=3,LocalAabb=new BoundingBox(new Vector3(-3),new Vector3(8))});
            object[] Baked(object[] c)=>((object[][])c[0])[(int)((object[][])c[1]).Single(i=>(uint)i[0]==9050)[1]];
            var intactFrame=Capture();var intact=Baked(intactFrame);Update(true);var bentFrame=Capture();var bentMesh=Baked(bentFrame);
            object damaged=bentModel[9050u]!;object damagedModel=damaged.GetType().GetField("Model")!.GetValue(damaged)!;
            var boneIndex=(Vector4I[])damagedModel.GetType().GetField("BlendIndices")!.GetValue(damagedModel)!;var boneWeight=(Vector4[])damagedModel.GetType().GetField("BlendWeights")!.GetValue(damagedModel)!;
            float[] a=(float[])intact[1],d=(float[])bentMesh[1];int each=a.Length/48;float worst=0,most=0,still=0,uv=0;
            for(int m=0;m<3;m++)for(int v=0;v<each;v++){int slot=(m*each+v)*16;var delta=new Vector3(d[slot]-a[slot],d[slot+1]-a[slot+1],d[slot+2]-a[slot+2]);var cube=Cube(m==1?spin:Matrix.Identity,true);
                var index=new Vector4UByte((byte)boneIndex[v].X,(byte)boneIndex[v].Y,(byte)boneIndex[v].Z,(byte)boneIndex[v].W);
                if(m==2)still=Math.Max(still,delta.Length());else{most=Math.Max(most,delta.Length());worst=Math.Max(worst,(delta-cube.ComputeBoneOffset(ref index,ref boneWeight[v])).Length());}
                uv=Math.Max(uv,Math.Abs(d[slot+6]-a[slot+6])+Math.Abs(d[slot+7]-a[slot+7]));}
            Console.WriteLine($"RAYSCENE damage: moved up to {most:F3} m, off by {worst:F6} m, intact neighbour {still:F6} m");
            Check(boneIndex.Length==each&&most>.3f&&worst<2e-3f,"damaged cubes are baked bent like the raster, also when rotated");
            Check(still==0&&uv==0,"an intact cube in the same cell and the texture stay where they were");
            Check((int)bentMesh[0]!=(int)intact[0]&&Signature(Frame(bentFrame,8))!=Signature(Frame(intactFrame,8)),"damage gives the mesh a new revision, so SE-RT rebuilds it");
            Check(ReferenceEquals(Baked(Capture()),bentMesh),"without new damage the bent mesh is reused");
            Update(false);var repaired=(float[])Baked(Capture())[1];Check(repaired.Length==a.Length&&repaired.AsSpan().SequenceEqual(a),"repairing the armor straightens its ray mesh");
            // The DX11 bake reads the same cube from the instance buffer's bytes.
            var dx=Assembly.LoadFrom(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../../Anomaly/ClientPlugin/bin/Release/net10.0/Anomaly.dll"))).GetTypes().Single(t=>t.Name=="Dx11RayScene");
            const BindingFlags inner=BindingFlags.Static|BindingFlags.NonPublic;var packed=new byte[128];float dxWorst=0;
            var sample=Cube(spin,true);System.Runtime.InteropServices.MemoryMarshal.Write(packed.AsSpan(64),in sample);var dxBones=(Vector3[])dx.GetMethod("CubeBones",inner)!.Invoke(null,new object[]{packed,64})!;
            for(int v=0;v<each;v++){var raw=new float[16];for(int k=0;k<4;k++){raw[8+k]=boneIndex[v][k];raw[12+k]=boneWeight[v][k];}var index=new Vector4UByte((byte)boneIndex[v].X,(byte)boneIndex[v].Y,(byte)boneIndex[v].Z,(byte)boneIndex[v].W);
                dxWorst=Math.Max(dxWorst,((Vector3)dx.GetMethod("CubeBend",inner)!.Invoke(null,new object[]{dxBones,raw,0})!-sample.ComputeBoneOffset(ref index,ref boneWeight[v])).Length());}
            var plain=Cube(spin,false);System.Runtime.InteropServices.MemoryMarshal.Write(packed.AsSpan(64),in plain);
            Check(dxWorst<2e-3f&&dx.GetMethod("CubeBones",inner)!.Invoke(null,new object[]{packed,64})==null,"the DX11 bake bends a cube the same way and leaves an intact one alone");
            foreach(uint gone in new uint[]{9050,9051})scene.Process(new MyRenderMessageRemoveRenderObject{ID=gone});
        }
        // Rays see the main view's detail level. The draws leave other levels in RenderModel (shadow cascades, probes), natively owned actors leave an old one.
        var actorTable=typeof(VulkanScene).GetField("buildActors",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(scene)!;var modelCache=typeof(VulkanScene).GetField("models",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(scene)!;
        var select=typeof(VulkanScene).GetMethod("SelectRepresentation",BindingFlags.Instance|BindingFlags.NonPublic)!;var getLod=modelCache.GetType().GetMethod("GetLod")!;
        void Lodding(MyGlobalLoddingSettings global){var settings=new MyNewLoddingSettings{Global=global};var message=new MyRenderMessageUpdateNewLoddingSettings();message.Settings.CopyFrom(settings);scene.Process(message);}
        var lodding=MyGlobalLoddingSettings.Default;lodding.IsUpdateEnabled=true;lodding.EnableLodSelection=false;lodding.MaxTransitionInSeconds=.25f;Lodding(lodding);bool actorLods=scene.ActorLodsEnabled;scene.ActorLodsEnabled=true;
        bool newViewsBefore=scene.NewActorViewsEnabled;
        foreach(var (id,newViews) in new[]{(9001u,false),(9002u,false),(9020u,false),(9001u,true),(9002u,true)})
        {
            scene.NewActorViewsEnabled=newViews;string path=newViews?" (new pipeline)":"";
            object actor=((System.Collections.IDictionary)actorTable)[id]!;object root=actor.GetType().GetField("Model")!.GetValue(actor)!;int levels=((float[])root.GetType().GetField("LodDistances")!.GetValue(root)!).Length;
            object[] Seen(){var c=Capture();return ((object[][])c[0])[(int)((object[][])c[1]).Single(i=>(uint)i[0]==id)[1]];}
            var near=Seen();bool steady=true;
            for(int lod=0;lod<=levels;lod++){select.Invoke(scene,new[]{actor,getLod.Invoke(modelCache,new[]{root,(object)lod})!,lod});steady&=ReferenceEquals(Seen(),near);}
            Check(levels>0&&steady,"the ray mesh of actor "+id+path+" ignores the level a draw selected last ("+(levels+1)+" levels)");
            // Backing away 200 m swaps to a coarser level once, and turning or waiting there changes nothing more.
            var meshesSeen=new List<object>();
            for(int step=0;step<=40;step++){scene.SetCamera(camera+new Vector3D(0,0,Math.Min(step,20)*10),MyTimeSpan.Zero,1f/60);scene.LatchFrame();for(int wait=0;wait<8;wait++){var mesh=Seen();if(meshesSeen.Count==0||!ReferenceEquals(meshesSeen[^1],mesh))meshesSeen.Add(mesh);}}
            Console.WriteLine("RAYSCENE actor "+id+path+" levels while backing away: "+string.Join(" > ",meshesSeen.Select(m=>((int[])((object[])m)[2]).Length/3)));
            Check(meshesSeen.Count>1&&meshesSeen.Count<=levels+1&&((int[])((object[])meshesSeen[^1])[2]).Length<((int[])near[2]).Length,"actor "+id+path+" steps down through its levels once each with distance");
            scene.SetCamera(camera,MyTimeSpan.Zero,1f/60);scene.LatchFrame();for(int wait=0;wait<400;wait++)near=Seen();
            Check(((int[])near[2]).Length==((int[])((object[])meshesSeen[0])[2]).Length,"actor "+id+path+" returns to its near level");
        }
        Lodding(default);scene.ActorLodsEnabled=actorLods;scene.NewActorViewsEnabled=newViewsBefore;
        // The real astronaut: unknown until its first pose, then its own mesh with this frame's bones; first person hides the head from the camera.
        scene.Process(new MyRenderMessageCreateRenderCharacter{ID=9030,Model=Path.Combine(content,"Models/Characters/Astronaut/SE_astronaut.mwm"),DebugName="ray character",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,-1,-4)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        int boneCount=256;scene.Process(new MyRenderMessageSetCharacterSkeleton{CharacterID=9030,SkeletonBones=Enumerable.Range(0,boneCount).Select(_=>new MySkeletonBoneDescription{SkinTransform=Matrix.Identity,Parent=-1}).ToArray(),SkeletonIndices=null});
        object[] Body(object[] c)=>((object[][])c[1]).Single(i=>(uint)i[0]==9030);
        Check((int)Body(Capture())[1]==-1,"a character without a pose is an unknown occupant, not its bind pose");
        void Pose(float x)=>scene.Process(new MyRenderMessageSetCharacterTransforms{CharacterID=9030,BoneAbsoluteTransforms=Enumerable.Repeat(Matrix.CreateTranslation(x,0,0),boneCount).ToArray()});
        Pose(.25f);var posedCapture=Capture();var body=Body(posedCapture);var bodyParts=(object[])body[3];
        Check((int)body[1]>=0&&bodyParts.All(p=>((float[])((object[])p)[3]).Length==boneCount*16&&((float[])((object[])p)[3])[12]==.25f&&ReferenceEquals(((object[])p)[3],((object[])bodyParts[0])[3])),"a posed character is captured with one palette for its whole skeleton");
        Console.WriteLine("RAYSCENE character parts: "+string.Join(", ",bodyParts.Select(p=>{var part=(object[])((object[])p)[0];return part[3]+"/"+part[5]+(((object[])p)[4]!=null?"/optics":"");})));
        // Which side of a triangle the game draws: the share whose cross(b-a,c-a) points along the authored normal.
        double Along(object[] mesh){var v=(float[])mesh[1];var t=(int[])mesh[2];int along=0,all=0;Vector3 At(int i,int o)=>new Vector3(v[i*16+o],v[i*16+o+1],v[i*16+o+2]);
            for(int i=0;i<t.Length;i+=3){var side=Vector3.Cross(At(t[i+1],0)-At(t[i],0),At(t[i+2],0)-At(t[i],0));if(side.LengthSquared()<1e-14f)continue;all++;if(Vector3.Dot(side,At(t[i],3)+At(t[i+1],3)+At(t[i+2],3))>0)along++;}return along/(double)all;}
        double bodySide=Along(((object[][])posedCapture[0])[(int)body[1]]),armorSide=Along(armorMesh);Console.WriteLine($"RAYSCENE winding along normal: astronaut {bodySide:P1}, armor {armorSide:P1}");
        Check(bodySide<.05&&armorSide<.05,"models are wound clockwise from outside: cross(b-a,c-a) points into the body, which SE-RT's camera rays rely on");
        var bodyGeometry=Build(Frame(posedCapture,6));int bodyAt=IndexOf(bodyGeometry,9030);
        Check(Field<uint>(Field<Array>(bodyGeometry,"Instances").GetValue(bodyAt)!,"Root")!=uint.MaxValue&&Field<int[]>(bodyGeometry,"SkinRoots").Length>=1,"SE-RT builds the character as a mesh it skins every frame");
        Pose(.5f);foreach(string hiddenPart in new[]{"Astronaut_head","Head","Spacesuit_hood"})scene.Process(new MyRenderMessageUpdateModelProperties{ID=9030,MaterialName=VRage.Utils.MyStringId.GetOrCompute(hiddenPart),FlagsChange=new RenderFlagsChange{Remove=RenderFlags.Visible}});
        var hiddenCapture=Capture();var hiddenParts=(object[])Body(hiddenCapture)[3];
        Check(hiddenParts.Length==bodyParts.Length&&hiddenParts.Count(p=>(bool)((object[])p)[6]) is int left&&left>0&&left<hiddenParts.Length&&bodyParts.All(p=>!(bool)((object[])p)[6])&&((float[])((object[])bodyParts[0])[3])[12]==.25f,"first person marks the head as hidden and leaves the last frame's pose alone");
        Check(Signature(Frame(hiddenCapture,7))==Signature(Frame(posedCapture,6)),"moving and hiding the head need no new scene");Refresh(bodyGeometry,Frame(hiddenCapture,7));
        Check(Field<System.Numerics.Matrix4x4[]>(bodyGeometry,"Poses").Any(m=>m.M41==.5f)&&!Field<System.Numerics.Matrix4x4[]>(bodyGeometry,"Poses").Any(m=>m.M41==.25f),"Refresh moves the bones in place");
        {
            // Workers bake large meshes: nothing is captured half-made, and the last mesh stays until the next is done.
            int Missing()=>(int)typeof(VulkanScene).GetField("rayMissing",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(scene)!;
            object[] Row(object[] c)=>((object[][])c[1]).SingleOrDefault(i=>(uint)i[0]==9060);object[] MeshOf(object[] c)=>((object[][])c[0])[(int)Row(c)[1]];
            void Cubes(int n)=>scene.Process(new MyRenderMessageUpdateRenderCubeInstanceBuffer{ID=9061,InstanceData=Enumerable.Range(0,n).Select(k=>new VRage.MyCubeInstanceData{LocalMatrix=Matrix.CreateTranslation(k*2.5f,0,0)}).ToList(),Capacity=n});
            (object[] Capture,bool Kept) Settled(object[] old){bool kept=true;for(int t=0;t<2000;t++){var c=Capture();var row=Row(c);if(row!=null&&!ReferenceEquals(MeshOf(c),old))return(c,kept);kept&=old==null?row==null&&Missing()>0:row!=null&&Missing()==0;Thread.Sleep(1);}throw new Exception("a ray mesh was never finished");}
            VulkanScene.RayInlineVertices=0;
            scene.Process(new MyRenderMessageCreateRenderEntity{ID=9060,Model=side,DebugName="ray worker",WorldMatrix=MatrixD.CreateTranslation(camera+new Vector3D(0,4,-3)),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
            scene.Process(new MyRenderMessageCreateRenderInstanceBuffer{ID=9061,Type=MyRenderInstanceBufferType.Cube});Cubes(400);
            scene.Process(new MyRenderMessageSetInstanceBuffer{ID=9060,InstanceBufferId=9061,InstanceCount=400,LocalAabb=new BoundingBox(new Vector3(-3),new Vector3(1000,3,3))});
            var made=Settled(null);Check(made.Kept,"a mesh still being baked is left out and counted as missing, not shown as an unknown box");
            int before=((int[])MeshOf(made.Capture)[2]).Length;Cubes(300);var fewer=Settled(MeshOf(made.Capture));
            Check(fewer.Kept&&before/400==((int[])MeshOf(fewer.Capture)[2]).Length/300,"changed blocks keep the last mesh until the new one is done, which has them all");
            VulkanScene.RayInlineVertices=long.MaxValue;foreach(uint gone in new uint[]{9060,9061})scene.Process(new MyRenderMessageRemoveRenderObject{ID=gone});
            // A longer range takes in the block at 400 m, and the default leaves it out again.
            var range=typeof(VulkanScene).GetField("RayRange",BindingFlags.Instance|BindingFlags.NonPublic)!;bool Far()=>((object[][])Capture()[1]).Any(i=>(uint)i[0]==9003);
            range.SetValue(scene,512d);bool reached=Far();range.SetValue(scene,256d);Check(reached&&!Far(),"the range option widens the captured scene");
            Check(scene.SetRayRange(5000)==VulkanScene.RayRangeMaximum&&scene.SetRayRange(float.NaN)==VulkanScene.RayRangeDefault,"odd ranges are brought into bounds");
            // Rows are written again only while every tenant allows it, never within the frames still being read, and hold the same values.
            string Text(object[] c)=>string.Join("|",((object[][])c[1]).Select(r=>r[0]+","+r[1]+","+string.Join(" ",(float[])r[2])+","+string.Join(" ",(float[])r[4])));
            var fresh=Capture();var kept=Capture();Check(!((object[][])fresh[1]).Intersect((object[][])kept[1]).Any(),"tenants may keep a frame's rows by default");
            string expected=Text(kept);scene.SetRayRowReuse(true);var ring=Enumerable.Range(0,5).Select(_=>Capture()).ToArray();
            Check(ring.All(c=>Text(c)==expected)&&ReferenceEquals(((object[][])ring[0][1])[0],((object[][])ring[4][1])[0])&&!Enumerable.Range(1,3).Any(i=>((object[][])ring[0][1]).Intersect((object[][])ring[i][1]).Any()),"reused rows hold the same scene and skip the frames in flight");
            scene.SetRayRowReuse(false);var late=Capture();Check(Text(late)==expected&&!ring.Any(c=>((object[][])c[1]).Intersect((object[][])late[1]).Any())&&Text(kept)==expected,"a tenant that keeps rows gets its own");
        }
        foreach(uint id in new uint[]{9001,9002,9003,9020,9021,9030})scene.Process(new MyRenderMessageRemoveRenderObject{ID=id});
        return checks;
    }
}
