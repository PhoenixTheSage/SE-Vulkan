using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using VRage.Utils;
using VRageMath;
using VRageRender;
class Program
{
    static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static int Main(string[] args)
    {
        string bin = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (c,n) => File.Exists(Path.Combine(bin,n.Name+".dll")) ? c.LoadFromAssemblyPath(Path.Combine(bin,n.Name+".dll")) : null;
        Run(); return 0;
    }
    static void Run()
    {
        ParallelTasks.Parallel.Scheduler = new ParallelTasks.FakeTaskScheduler();
        var material = new MyTransparentMaterial(MyStringId.GetOrCompute("HudTriangleTest"), MyTransparentMaterialTextureType.FileTexture,
            "unused.dds", null, 1, false, false, Vector4.One, Vector4.Zero, Vector4.One, Vector4.One, false, false);
        MyTransparentMaterials.AddMaterial(material);
        var scene = new VulkanScene(); var backend = new NativeBackend();
        using var renderer = new VulkanBillboards(scene,backend);
        var triangle = new MyTriangleBillboard { Material=material.Id, BlendType=MyBillboard.BlendTypeEnum.PostPP,
            CustomViewProjection=-1, Color=Vector4.One, ColorIntensity=1,
            Position0=new(101,202,297), Position1=new(104,202,297), Position2=new(101,206,297), Position3=new(999),
            UV0=new(.1f,.2f), UV1=new(.7f,.2f), UV2=new(.1f,.9f), Normal0=Vector3.Forward };
        var snapshot=(MyTriangleBillboard)typeof(VulkanBillboards).GetMethod("Copy",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,new object[]{triangle});
        triangle.UV0=Vector2.Zero; triangle.Normal0=Vector3.Zero; triangle.Position0=Vector3D.Zero;
        Check(snapshot.UV0==new Vector2(.1f,.2f) && snapshot.Normal0==Vector3.Forward && snapshot.Position0.X==101,"pooled triangle snapshot owns subtype, UVs, normal and positions");
        var shared=new MySharedData(); shared.AddPersistentBillboard(snapshot); shared.BeforeRender(null);
        renderer.Draw(shared);
        Check(backend.BillboardPackets.Count==1,"persistent HUD triangle reaches Vulkan packet queue");
        var packet=backend.BillboardPackets[0]; var v=packet.Vertices;
        Check(v[0]==1 && v[1]==2 && v[2]==-3 && v[3]==.1f && v[4]==.2f && v[8]==.7f && v[14]==.9f,"camera-relative triangle geometry retains final atlas UVs");
        bool degenerate=true; for(int i=0;i<5;i++) degenerate &= v[10+i]==v[15+i];
        Check(degenerate,"second indexed triangle is degenerate rather than a spurious HUD quad");
        Check(packet.Bucket==4 && BitConverter.ToSingle(packet.Data,40)==-1,"PostPP blend bucket and supplied normal survive submission");
        shared.ClearPersistentBillboards(); backend.BillboardPackets.Clear();
        shared.AddPersistentBillboard(new MyBillboard {Material=material.Id, CustomViewProjection=-1, ColorIntensity=1, UVSize=Vector2.One,
            Position0=new(0,1,0),Position1=new(1,1,0),Position2=new(1,0,0),Position3=new(0,0,0)});
        shared.BeforeRender(null); renderer.Draw(shared);
        v=backend.BillboardPackets[0].Vertices;
        Check(v[10]!=v[15] && v[3]==0 && v[8]==1 && v[14]==1,"ordinary quad keeps fourth corner and rectangular UVs");
        shared.ClearPersistentBillboards(); backend.BillboardPackets.Clear();
        // Deliberately vary corner distance: an opaque background submitted
        // first must stay behind the text/cursor submitted after it.
        for (int i=0;i<32;i++)
        {
            var layer=new MyTriangleBillboard {Material=material.Id, BlendType=MyBillboard.BlendTypeEnum.PostPP,
                CustomViewProjection=-1, Color=new Vector4(i/32f,0,0,1), ColorIntensity=1,
                Position0=new(100+i,202,299.95),Position1=new(101+i,202,299.95),Position2=new(100+i,203,299.95)};
            // Rich HUD's actual entry point is the transient billboard list.
            shared.Billboards.Read.Billboards.Add(layer);
        }
        renderer.Draw(shared);
        Check(backend.BillboardPackets.Count==32,"transient Rich HUD triangle list reaches Vulkan");
        for(int i=0;i<32;i++)
            Check(BitConverter.ToSingle(backend.BillboardPackets[i].Data,0)==i/32f,"PostPP layer order "+i);
        // Forked emission (plan 2.2): collect on this thread, flares and emission on a worker, finish
        // here. Equals serial emission with the flare billboard queued first, both when the worker's
        // packets are kept and when a texture miss makes the finish re-emit on this thread.
        string Signature()=>string.Join("|",backend.BillboardPackets.ConvertAll(p=>p.Texture+","+p.Flags+","+p.Bucket+","+string.Join(",",p.Vertices)+","+Convert.ToBase64String(p.Data)));
        void Flare()=>renderer.AddPointBillboard(material.Id,Vector4.One,new Vector3D(110,200,280),2,0);
        VulkanBillboards.Verify=true;
        backend.BillboardPackets.Clear();Flare();renderer.Draw(shared);string serial=Signature();
        foreach(bool resident in new[]{true,false})
        {
            ClientPlugin.Rendering.Content.VulkanTextureCache.Resident=resident;backend.BillboardPackets.Clear();
            // Collect fills the Apply-side buffers; Latch (the hand-off, milestone 6) gives them to emission.
            renderer.Collect(shared);renderer.Latch();var worker=new System.Threading.Thread(()=>renderer.EmitAhead(Flare));worker.Start();worker.Join();renderer.FinishAhead();
            Check(Signature()==serial&&backend.BillboardPackets.Count==33,resident?"forked flares and billboards match serial packets":"texture miss falls back to the same packets on the render thread");
        }
        ClientPlugin.Rendering.Content.VulkanTextureCache.Resident=true;
        Check(renderer.AheadFrames==1&&renderer.AheadFallbacks==1,"fork counters record one kept and one re-emitted frame");
        Check(renderer.VerifyMatches==1&&renderer.VerifyMismatches==0,"verify mode re-emits the kept frame on this thread and finds it identical");VulkanBillboards.Verify=false;
        HudFollowsInterpolatedCamera(scene,backend,renderer,shared,material.Id);
    }
    // Motion interpolation draws from a camera blended between updates, while Rich HUD places its quads 5 cm in
    // front of the game's camera. The HUD must stay screen-locked to the drawn camera; world-anchored billboards
    // and nearby world-blend billboards keep their world position.
    static void HudFollowsInterpolatedCamera(VulkanScene scene,NativeBackend backend,VulkanBillboards renderer,MySharedData shared,MyStringId material)
    {
        shared.ClearPersistentBillboards(); shared.Billboards.Read.Billboards.Clear(); backend.BillboardPackets.Clear();
        MatrixD game=MatrixD.CreateFromYawPitchRoll(.3,.1,0); game.Translation=new(100,200,300);
        MatrixD drawn=MatrixD.CreateFromYawPitchRoll(.3+MathHelper.ToRadians(1),.1,0); Vector3D drawnPosition=new(100.004,199.998,300.003); drawn.Translation=drawnPosition;
        scene.GameCameraWorld=game; scene.CameraWorld=drawn; scene.Environment.CameraPosition=drawnPosition;
        Vector3D[] local={new(-.02,.01,-.05),new(.02,.01,-.05),new(-.02,-.01,-.05)};
        MyTriangleBillboard Triangle(MyBillboard.BlendTypeEnum blend,double scale)=>new MyTriangleBillboard{Material=material,BlendType=blend,CustomViewProjection=-1,Color=Vector4.One,ColorIntensity=1,
            Position0=Vector3D.Transform(local[0]*scale,game),Position1=Vector3D.Transform(local[1]*scale,game),Position2=Vector3D.Transform(local[2]*scale,game),Normal0=(Vector3)game.Backward};
        var hud=Triangle(MyBillboard.BlendTypeEnum.PostPP,1); var far=Triangle(MyBillboard.BlendTypeEnum.PostPP,1000); var world=Triangle(MyBillboard.BlendTypeEnum.Standard,1);
        Vector3D farCorner=far.Position0, worldCorner=world.Position0;
        shared.Billboards.Read.Billboards.Add(hud); shared.Billboards.Read.Billboards.Add(far); shared.Billboards.Read.Billboards.Add(world);
        renderer.Draw(shared);
        Check(backend.BillboardPackets.Count==3,"blended-camera frame emits HUD, far PostPP and world billboards");
        MatrixD drawnRotation=drawn; drawnRotation.Translation=Vector3D.Zero; MatrixD toView=MatrixD.Transpose(drawnRotation);
        NativeBillboardDraw Packet(uint bucket,int nth){foreach(var p in backend.BillboardPackets)if(p.Bucket==bucket&&nth--==0)return p;throw new Exception("missing bucket "+bucket);}
        Vector3D Corner(NativeBillboardDraw p,int i)=>new(p.Vertices[i*5],p.Vertices[i*5+1],p.Vertices[i*5+2]);
        var hudPacket=Packet(4,0); double error=0;
        for(int i=0;i<3;i++) error=Math.Max(error,(Vector3D.TransformNormal(Corner(hudPacket,i),toView)-local[i]).Length());
        Check(error<1e-6,"HUD triangle keeps its game-camera screen position under the drawn camera (error "+error.ToString("E2")+" m)");
        Vector3 normal=new(BitConverter.ToSingle(hudPacket.Data,32),BitConverter.ToSingle(hudPacket.Data,36),BitConverter.ToSingle(hudPacket.Data,40));
        Check((normal-(Vector3)drawn.Backward).Length()<1e-5f,"HUD triangle normal follows the drawn camera");
        Check((Corner(Packet(4,1),0)-(farCorner-drawnPosition)).Length()<1e-3,"PostPP billboard beyond the rebase radius keeps its world position");
        Check((Corner(Packet(1,0),0)-(worldCorner-drawnPosition)).Length()<1e-6,"near Standard-blend billboard keeps its world position");
        scene.GameCameraWorld=scene.CameraWorld=MatrixD.CreateTranslation(100,200,300); scene.Environment.CameraPosition=new(100,200,300);
        shared.Billboards.Read.Billboards.Clear(); backend.BillboardPackets.Clear();
    }
}
