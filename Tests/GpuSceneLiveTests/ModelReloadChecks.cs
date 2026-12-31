using System.Reflection;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

partial class Program
{
    // CreateRenderEntity with ForceReload replaces a model whose geometry the published GPU scene still lists: in-place
    // membership changes keep the list, and the frame split releases the old meshes before the next Build even removes
    // their actor. Recording then stopped with "resident stock geometry generation disappeared".
    static void ModelReloadChecks(NativeBackend backend,VulkanScene scene,string content,Func<byte[]> frame,Action<bool,string> check)
    {
        if(!VulkanScene.GpuInPlaceMembership||!backend.GpuSceneReady)throw new Exception("the reload lane needs in-place GPU scene membership");
        var actors=(System.Collections.IDictionary)typeof(VulkanScene).GetField("actors",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(scene)!;
        bool Owned(uint id)=>(bool)actors[id]!.GetType().GetProperty("GpuOwned")!.GetValue(actors[id])!;
        string model=Path.Combine(content,"Models/Cubes/Large/Shelf_1.mwm");
        void Create(bool reload)=>scene.Process(new MyRenderMessageCreateRenderEntity{ID=201,Model=model,DebugName="reloaded",ForceReload=reload,
            WorldMatrix=MatrixD.CreateTranslation(1.5,0,-5),Flags=RenderFlags.Visible|RenderFlags.CastShadows});
        void Remove()=>scene.Process(new MyRenderMessageRemoveRenderObject{ID=201});
        // The frame split's order: Apply processes the messages, the hand-off releases, then Build publishes.
        scene.FrameSplit=true;
        byte[] Next(){scene.FlushModelReleases();return frame();}

        Create(false);Next();var expected=Next();
        check(Owned(200)&&Owned(201),"both models are published by the GPU scene");
        Remove();var alone=Next();check(!alone.SequenceEqual(expected),"the reloaded model is visible in the fixture");
        // The last user is already gone, and only an in-place removal has happened since: the list still names the model.
        Create(true);
        check(Next().SequenceEqual(expected)&&Next().SequenceEqual(expected),"a model reloaded after its last user left keeps its image");
        Remove();Create(true);
        check(Next().SequenceEqual(expected)&&Next().SequenceEqual(expected),"a model removed and reloaded in one frame keeps its image");
        check(Owned(201),"the reloaded model returns to the GPU scene");
        // SE_VULKAN_GPU_OPAQUE_HELD_MESH_MB=0 frees them by a publication at once; otherwise they wait for the next one.
        bool eager=Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_HELD_MESH_MB")=="0";ulong most=0;int interval=VulkanScene.GpuRegisterInterval;
        for(int turn=0;turn<40;turn++)
        {
            // The game's registration window too: the new model then draws through the CPU path first.
            VulkanScene.GpuRegisterInterval=turn<20?interval:8;most=Math.Max(most,backend.GetGpuHeldMeshes()[0]);
            Remove();if(turn%3==0)Next();Create(true);
            if(!Next().SequenceEqual(expected))throw new Exception("reload "+turn+" changed the image");
        }
        VulkanScene.GpuRegisterInterval=interval;
        check(true,"40 reloads in a row keep the image");Next();Next();var held=backend.GetGpuHeldMeshes();
        Console.WriteLine("Held meshes: most "+most+", now "+held[0]+" ("+held[1]+" bytes), publications "+backend.GetGpuTopologyCounts()[5]);
        check(eager?held[0]==0:most>0,eager?"an eager limit leaves no replaced mesh behind":"replaced meshes wait for the published topology to drop them");
        backend.PublishGpuScene(15,0,0);check(backend.GetGpuHeldMeshes()[0]==0&&backend.GetGpuHeldMeshes()[1]==0,"the next publication frees every replaced mesh");
        check(Next().SequenceEqual(expected),"the publication that frees them keeps the image");
        Remove();check(Next().SequenceEqual(alone)&&Next().SequenceEqual(alone),"removing the reloaded model leaves the other model's image");
        scene.Clear();frame();
        var stats=backend.GetStats();
        check(stats.ValidationEnabled!=0&&stats.ValidationErrors==0,"model reload has zero core/synchronization errors: "+stats.Detail);
    }
}
