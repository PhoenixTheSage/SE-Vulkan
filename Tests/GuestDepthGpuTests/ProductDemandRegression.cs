using System.Reflection;
using ClientPlugin.Rendering;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Shaders;
using VRageMath;
using VRageRender;

partial class Program
{
    static int ProductDemandRegression(Assembly core,string output,NativeBackend backend,MatrixD projection,MyEnvironmentLightData light)
    {
        int checks=0;
        void Check(bool value,string message){if(!value)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
        const BindingFlags flags=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
        object Call(string type,string method,params object[] args)=>core.GetType("ClientPlugin."+type,true).GetMethod(method,flags).Invoke(null,args);
        // Core and renderer intentionally share no plugin type identity.
        var method=core.GetType("ClientPlugin.Backend.GuestBridgeClient",true).GetMethod("Submit",flags);
        var callback=Delegate.CreateDelegate(typeof(Action<>).MakeGenericType(method.GetParameters()[0].ParameterType),method);
        var products=new[]{"CameraVelocity","LinearDepth","HiZ","HistoryCopy","ReactiveClear","LitMips"};
        ulong[] Executions()
        {
            var list=(System.Collections.IEnumerable)Call("Backend.GuestPassList","Snapshot");
            var counts=new ulong[products.Length];
            foreach(var p in list)
            {
                var t=p.GetType();string id=(string)t.GetField("Id").GetValue(p);int i=Array.IndexOf(products,id.Replace("anomaly.owned.",""));
                if(i<0)continue;
                ulong pipeline=(ulong)t.GetField("Pipeline").GetValue(p);
                counts[i]=BitConverter.ToUInt64(GuestBridge.ExecutionStatus(pipeline),16);
            }
            return counts;
        }
        bool legacy=Environment.GetEnvironmentVariable("ANOMALY_TEST_PRODUCT_DEMAND_ONLY")=="legacy";
        ulong rawPipeline=0,rawResult=0;
        if(!legacy)
        {
            using var compiler=VulkanShaderCompiler.CreateBundled(Path.Combine(output,"DemandCache"));
            string file=Path.Combine(output,"demand-raw-motion.hlsl");
            File.WriteAllText(file,"Texture2D<float2> Motion:register(t0);RWStructuredBuffer<float2> Result:register(u0);[numthreads(1,1,1)]void main(uint3 id:SV_DispatchThreadID){Result[0]=Motion.Load(int3(0,0,0))+float2(1,2);}");
            var shader=compiler.Compile(new VulkanShaderRequest{SourcePath=file,EntryPoint="main",Profile="cs_5_0"});
            rawPipeline=backend.TenantCreateCompute(SpirvRuntimeModule.Prepare(File.ReadAllBytes(shader.SpirvPath)),"main");
            rawResult=backend.TenantCreateBuffer(16);
        }
        Check(GuestBridge.ProductDemandVersion()==(legacy?0:1),legacy?"older native library remains supported without demand exports":"native demand capability version 1");
        Check(!GuestBridge.SetProductDemand(GuestBridge.ResourceEpoch,0,128),"managed boundary rejects unknown product bits");
        if(!legacy)
        {
            GuestBridge.SetDisplayFlags(4);
            Check((GuestBridge.RequiredProducts()&33)==33,"renderer-owned temporal service explicitly requests velocity/reactive products");
            GuestBridge.SetDisplayFlags(0);
        }
        Check(!GuestBridge.SetProductDemand(GuestBridge.ResourceEpoch+1,0,0),"managed boundary rejects stale device epoch");
        var before=Executions();
        double turn=0;byte[] startFrame=null;
        for(int frame=0;frame<10;frame++)
        {
            bool enabled=(frame%5)>=1 && (frame%5)<=3;
            // Turn between the enabled frames, so the previous and current matrices differ.
            if(enabled)turn+=.02;
            var viewProjection=MatrixD.CreateRotationY(turn)*projection;
            Call("Buffers.BufferCatalog","SetConsumerDemand","fixture.native-stage",enabled?
                new[]{"velocity","linearDepth","hiZ","historyColor","historyDepth","reactiveMask","litMips"}:Array.Empty<string>());
            backend.BeginPacketCollection();
            backend.QueueWorld(WorldConstants.Frame(backend.WorldFrameLayout,MatrixD.Identity,projection,64,64,light),NativeBackend.MatrixValues(viewProjection),NativeBackend.MatrixValues(MatrixD.Invert(viewProjection)));
            Check(backend.BeginFrame(viewProjection,Vector3.Forward,Vector3.One,Vector3.Zero,Color.Black),"demand frame begins "+frame);
            if(!legacy && frame%5==0)
            {
                GuestBridge.Reset();var fallback=GuestBridge.ProductDemandState();
                Check(BitConverter.ToUInt32(fallback,24)==0 && BitConverter.ToUInt32(fallback,28)==1,"absent frame demand retains resident-pipeline legacy fallback");
            }
            Check(Call("Backend.GuestFrame","Capture") is true,"immutable core frame captured "+frame);
            uint index=(uint)Call("Backend.GuestFrame","U32",16);
            Call("Backend.SceneView","Set",64,64,0d,0d,0d,0f,0f,-1f);
            Call("Backend.GuestPassList","SubmitFrame",callback);
            if(!legacy)
            {
                bool refused=false;
                try{GuestBridge.SetProductDemand(GuestBridge.ResourceEpoch,index+1,0);}catch(InvalidOperationException){refused=true;}
                Check(refused,"native boundary rejects wrong frame without replacing current demand");
                var state=GuestBridge.ProductDemandState();
                Check(BitConverter.ToUInt32(state,24)==1 && BitConverter.ToUInt32(state,28)==(enabled?1u:0u),"native motion admission follows this frame demand");
                if(!enabled)
                {
                    var rawImages=new ulong[10];rawImages[5]=0xFFFF000000000008UL;
                    Check(GuestBridge.SetStageBindings(index,new uint[]{13},rawImages,new uint[]{32},new uint[]{0},new uint[]{0},0),"raw-motion native-stage request accepted");
                    Check(BitConverter.ToUInt32(GuestBridge.ProductDemandState(),28)==1,"native-stage raw-motion reads override missing host demand");
                    Check(GuestBridge.SetStageBindings(index,Array.Empty<uint>(),Array.Empty<ulong>(),Array.Empty<uint>(),Array.Empty<uint>(),Array.Empty<uint>(),0),"temporary native-stage request cleared");
                    var tenant=new TenantList();tenant.Bind(128,4,0xFFFF000000000008UL);tenant.Bind(384,2,rawResult);
                    tenant.Command(1,0,rawPipeline,1,1,1);backend.TenantRecord(tenant.Commands,tenant.Bindings,tenant.Blob);
                    Check(BitConverter.ToUInt32(GuestBridge.ProductDemandState(),28)==1,"queued tenant raw-motion reads override missing host demand");
                }
                if(enabled)
                {
                    Check(GuestBridge.SetProductDemand(GuestBridge.ResourceEpoch,index,0),"explicit idle packet accepted");
                    Check(BitConverter.ToUInt32(GuestBridge.ProductDemandState(),28)==1,"queued raw-motion consumer overrides an omitted host requirement");
                    Check(GuestBridge.SetProductDemand(GuestBridge.ResourceEpoch,index,127),"complete demand restored");
                }
            }
            if(frame<5)backend.EndFrame();else backend.EndFrameAsync();
            backend.ReadbackGbufferColor(64,64); // Fence completion, outside any throughput measurement.
            if(!legacy && !enabled)
            {
                var pixels=new byte[16];backend.TenantReadback(rawResult,0,0,pixels);
                Check(Math.Abs(BitConverter.ToSingle(pixels,0)-1)<.001 && Math.Abs(BitConverter.ToSingle(pixels,4)-2)<.001,"tenant reads actual zero-motion pixels through the native backstop");
            }
            var after=Executions();
            // LitMips records copy/blit operations, rather than executing its handshake pipeline.
            for(int i=0;i<products.Length-1;i++)Check(after[i]-before[i]==(enabled?1UL:0UL),products[i]+" execution demand="+enabled+" frame="+frame);
            Check((Call("Buffers.BufferCatalog","Active","litMips")!=null)==enabled,"mip-chain publication follows demand");
            if(frame%5==1)Check(Call("Backend.GuestFrame","get_History") is false,"first resumed frame rejects old temporal history");
            // A demand start costs exactly the frame it happens in, as on DX11. The preserved older library loses one more.
            var packet=new byte[344];Check((bool)Call("Backend.GuestFrame","TryCopy",packet),"frame packet available "+frame);
            var native=new byte[344];Check(GuestBridge.TryGetFrame(native) && native.AsSpan(20,4).SequenceEqual(packet.AsSpan(20,4)) && native.AsSpan(200,64).SequenceEqual(packet.AsSpan(200,64)),"native and managed history agree "+frame);
            if(!legacy && frame%5==1)
            {
                startFrame=packet;
                Check(packet.AsSpan(136,64).SequenceEqual(packet.AsSpan(200,64)),"demand start publishes the current matrix as previous");
            }
            if(!legacy && frame%5==2)
            {
                Check(Call("Backend.GuestFrame","get_History") is true,"second demanded frame has valid temporal history");
                Check(packet.AsSpan(200,64).SequenceEqual(startFrame.AsSpan(136,64)) && !packet.AsSpan(136,64).SequenceEqual(packet.AsSpan(200,64)),"second demanded frame reprojects from the first one's camera");
                Check((ulong)core.GetType("ClientPlugin.Backend.GuestBridgeClient",true).GetField("colorHistoryImage",flags).GetValue(null)!=0,"second demanded frame reads the first one's color");
            }
            if(frame%5==3)Check(Call("Backend.GuestFrame","get_History") is true,"continuous demand recovers valid temporal history");
            if(!enabled)
                foreach(string name in new[]{"velocity","linearDepth","hiZ","historyColor","historyDepth","reactiveMask","litMips"})
                    Check(Call("Buffers.BufferCatalog","Active",name)==null,"idle catalog unpublished: "+name);
            before=after;
        }
        Check(backend.GetStats().ValidationEnabled!=0,"demand GPU gate requires validation enabled");
        Check(backend.GetStats().ValidationErrors==0,"demand transition has zero core/synchronization validation errors");
        return checks;
    }
}
