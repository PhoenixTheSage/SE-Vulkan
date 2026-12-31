using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Linq;
using ClientPlugin.Bootstrap;
using ClientPlugin.Rendering.Shaders;
namespace ClientPlugin.Rendering.Interop;
public sealed partial class NativeBackend {
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuModelFn(IntPtr ctx,IntPtr parts,uint count,uint old,out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuFamilyFn(IntPtr ctx,IntPtr thresholds,uint count,IntPtr levels,out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuSourceFn(IntPtr ctx,byte[] bytes,uint count,uint cube,out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuActorFn(IntPtr ctx,ref NativeGpuSceneActor actor,IntPtr appearances,uint count,out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuRootPosesFn(IntPtr ctx,IntPtr poses,uint count);GpuRootPosesFn gpuRootPoses;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuUpdatesFn(IntPtr ctx,IntPtr actors,uint count,IntPtr appearances,uint total);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuPublishFn(IntPtr ctx,uint views,uint references,uint draws);
    GpuModelFn gpuModel;GpuFamilyFn gpuFamily;GpuSourceFn gpuSource;GpuActorFn gpuActor;GpuUpdatesFn gpuUpdates;GpuPublishFn gpuPublish;
    GpuRefFrameFn gpuResidentFrame;
    public bool GpuSceneEnabled {get;}=Environment.GetEnvironmentVariable("SE_VULKAN_GPU_OPAQUE_SCENE")=="1";
    public bool GpuSceneReady{get;private set;}
    readonly HashSet<(bool,uint)> gpuShaders=new();
    public bool HasGpuShader(bool old,uint id)=>gpuShaders.Contains((old,id));
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuSupportedFn(IntPtr ctx,out uint supported);
    public bool GpuSceneSupported{get;private set;}
    private sealed class GpuStockShader
    {
        public uint Id;
        public bool Old;
        public VulkanShaderArtifact Vertex, Pixel;
    }

    public void ConfigureGpuScene(VulkanShaderLibrary library, string shaderDirectory) =>
        ConfigureGpuScene(library, shaderDirectory, null, null);

    private void ConfigureGpuScene(VulkanShaderLibrary library, string shaderDirectory,
        System.Threading.Tasks.Task<List<GpuStockShader>> prefetch, Action<string> report)
    {
        if (!GpuSceneEnabled || GpuSceneReady) return;
        Check(PassFunction<GpuSupportedFn>("sevk_gpu_scene_supported")(context, out uint supported), context);
        GpuSceneSupported = supported != 0;
        if (!GpuSceneSupported) return;

        var timing = System.Diagnostics.Stopwatch.StartNew();
        var shaders = prefetch?.GetAwaiter().GetResult();
        long wait = timing.ElapsedMilliseconds;
        void Initialize(GpuStockShader shader)
        {
            try { InitializeGpuStockPipeline(shader.Id, shader.Old, shader.Vertex, shader.Pixel); }
            catch (System.IO.InvalidDataException) when (shader.Old) { }
        }

        if (shaders != null)
        {
            foreach (var shader in shaders) Initialize(shader);
            report?.Invoke($"GPU stock shaders: cached prefetch waited {wait} ms, applied at {timing.ElapsedMilliseconds} ms");
        }
        else
        {
            PrepareGpuStockShaders(library, shaderDirectory, ShaderCache("gpu-stock"), cacheOnly: false, Initialize);
            report?.Invoke($"GPU stock shaders: synchronous preparation and initialization took {timing.ElapsedMilliseconds} ms");
        }

        ConfigureIndexedMotion();
        GpuSceneReady = true;
    }

    private static List<GpuStockShader> PrefetchGpuStockShaders(VulkanShaderLibrary library, string shaderDirectory, string cacheDirectory)
    {
        try
        {
            var shaders = new List<GpuStockShader>();
            return PrepareGpuStockShaders(library, shaderDirectory, cacheDirectory, cacheOnly: true, shaders.Add) ? shaders : null;
        }
        catch (Exception)
        {
            // Replay on the normal path for the original error and progress behavior.
            return null;
        }
    }

    private static bool PrepareGpuStockShaders(VulkanShaderLibrary library, string shaderDirectory, string cacheDirectory,
        bool cacheOnly, Action<GpuStockShader> use)
    {
        uint PipelineId(uint id) => id >= 256 && id < 278 ? id - 192 : id;
        var extras = WorldShaderVariants.Extra.Concat(ProbeShaderVariants.Extra)
            .Where(spec => WorldShaderVariants.WithoutDistanceFade(PipelineId(spec.Id)) < 96).ToArray();
        using var progress = cacheOnly ? null : new ShaderStartupProgress("GPU opaque materials",
            NativePassShaderVariants.Materials.Length + WorldShaderVariants.Materials.Length + extras.Length);
        using var compiler = VulkanShaderCompiler.CreateBundled(cacheDirectory);
        using var batch = compiler.CreateBatch(shaderDirectory);

        bool Prepare(uint id, bool old, VulkanShaderRequest vertex, Func<VulkanShaderRequest> pixel, string name)
        {
            var vs = batch.Compile(vertex, cacheOnly);
            if (vs == null) return false;
            var ps = batch.Compile(pixel(), cacheOnly);
            if (ps == null) return false;
            use(new GpuStockShader {
                Id = id, Old = old,
                Vertex = VulkanShaderArtifact.FromCompilation(vs, name + "-vs"),
                Pixel = VulkanShaderArtifact.FromCompilation(ps, name + "-ps"),
            });
            return true;
        }

        foreach (var variant in NativePassShaderVariants.Materials)
        {
            if (!Prepare(variant.Id, false, library.GpuOpaqueRequest(variant.Vertex), () => library.GpuOpaqueRequest(variant.Pixel), "gpu-new"))
                return false;
            progress?.Advance();
        }
        foreach (var variant in WorldShaderVariants.Materials)
        {
            try
            {
                if (!Prepare(variant.Id, true, library.GpuOpaqueRequest(variant.Vertex), () => library.GpuOpaqueRequest(variant.Pixel), "gpu-old"))
                    return false;
            }
            catch (System.IO.InvalidDataException) { }
            progress?.Advance();
        }
        foreach (var spec in extras)
        {
            try
            {
                if (!Prepare(PipelineId(spec.Id), true, library.GpuOpaqueExtraRequest(spec.Id, spec.Material, "Vertex", spec.Defines),
                    () => library.GpuOpaqueExtraRequest(spec.Id, spec.Material, "Pixel", spec.Defines), "gpu-old-extra"))
                    return false;
            }
            catch (System.IO.InvalidDataException) { }
            progress?.Advance();
        }
        return true;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuQueriesFn(IntPtr ctx,IntPtr views,uint count,IntPtr queries,uint capacity,out uint total);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuVisibilityFn(IntPtr ctx,IntPtr results,uint count);
    GpuQueriesFn gpuQueries;GpuVisibilityFn gpuVisibility;NativeFunctions.ContextFn gpuClear;
    public NativePassQuery[] GetGpuQueries(NativeGpuOpaqueView[] views)=>GetGpuQueries(views,views.Length);
    public unsafe NativePassQuery[] GetGpuQueries(NativeGpuOpaqueView[] views,int viewCount){if((uint)viewCount>(uint)views.Length)throw new ArgumentOutOfRangeException(nameof(viewCount));gpuQueries??=PassFunction<GpuQueriesFn>("sevk_gpu_scene_queries");fixed(NativeGpuOpaqueView* v=views){Check(gpuQueries(context,(IntPtr)v,(uint)viewCount,IntPtr.Zero,0,out uint total),context);var output=gpuQueryArray;if(output.Length!=total)gpuQueryArray=output=new NativePassQuery[total];fixed(NativePassQuery* q=output)Check(gpuQueries(context,(IntPtr)v,(uint)viewCount,(IntPtr)q,total,out total),context);return output;}}
    // Grow-only: the query count changes most frames in combat, and an exact-length array was reallocated each time.
    // The caller reads `count` entries before the next frame's call.
    public unsafe NativePassQuery[] GetGpuQueries(NativeGpuOpaqueView[] views,int viewCount,out int count){if((uint)viewCount>(uint)views.Length)throw new ArgumentOutOfRangeException(nameof(viewCount));gpuQueries??=PassFunction<GpuQueriesFn>("sevk_gpu_scene_queries");
        fixed(NativeGpuOpaqueView* v=views){Check(gpuQueries(context,(IntPtr)v,(uint)viewCount,IntPtr.Zero,0,out uint total),context);var output=gpuQueryGrown;if(output.Length<total)gpuQueryGrown=output=new NativePassQuery[Math.Max(total,(uint)output.Length*2)];
            fixed(NativePassQuery* q=output)Check(gpuQueries(context,(IntPtr)v,(uint)viewCount,(IntPtr)q,total,out total),context);count=(int)total;return output;}}
    NativePassQuery[] gpuQueryGrown=Array.Empty<NativePassQuery>();
    public unsafe void PublishGpuVisibility(NativePassQueryResult[] results,int count){if((uint)count>(uint)results.Length)throw new ArgumentOutOfRangeException(nameof(count));gpuVisibility??=PassFunction<GpuVisibilityFn>("sevk_gpu_scene_visibility");fixed(NativePassQueryResult* r=results)Check(gpuVisibility(context,(IntPtr)r,(uint)count),context);}
    // Reused while the query count holds (the caller reads it before the next frame's call); it was a new array per frame.
    NativePassQuery[] gpuQueryArray=Array.Empty<NativePassQuery>();
    public unsafe void PublishGpuVisibility(NativePassQueryResult[] results){gpuVisibility??=PassFunction<GpuVisibilityFn>("sevk_gpu_scene_visibility");fixed(NativePassQueryResult* r=results)Check(gpuVisibility(context,(IntPtr)r,(uint)results.Length),context);}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuTopologyFn(IntPtr ctx,[Out]ulong[] counts,uint count);
    GpuTopologyFn gpuTopology;
    GpuTopologyFn gpuComputeTimes;
    GpuTopologyFn gpuCpuCosts;bool gpuCpuCostsMissing;
    int gpuCpuCostsCount;
    public ulong[] GetGpuCpuCosts(){
        if(gpuCpuCostsMissing)return null;
        if(gpuCpuCosts==null){try{gpuCpuCosts=PassFunction<GpuTopologyFn>("sevk_gpu_scene_cpu_costs");}catch(EntryPointNotFoundException){gpuCpuCostsMissing=true;return null;}}
        // Newest native libraries take the most slots: 60 splits the family append (plan, idle wait), 56 adds the queue body and its parts, 50 the family append, 46 the
        // publication total, idle wait and fill timers, 40 the rest. Each refusal falls back to the next smaller count.
        int[] counts={60,56,50,46,40};if(gpuCpuCostsCount==0)gpuCpuCostsCount=counts[0];
        var values=new ulong[gpuCpuCostsCount];int result=gpuCpuCosts(context,values,(uint)values.Length);
        for(int i=System.Array.IndexOf(counts,gpuCpuCostsCount)+1;result!=0&&i>0&&i<counts.Length;i++){gpuCpuCostsCount=counts[i];values=new ulong[counts[i]];result=gpuCpuCosts(context,values,(uint)counts[i]);}
        Check(result,context);return values;
    }
    public ulong[] GetGpuComputeTimes(){gpuComputeTimes??=PassFunction<GpuTopologyFn>("sevk_gpu_scene_compute_times");var values=new ulong[11];Check(gpuComputeTimes(context,values,11),context);return values;}
    GpuTopologyFn gpuReferenceSizing;
    /// <summary>Visible-based reference sizing: capacity, worst case, observed (1/0), peak and latest GPU totals, growths, floor.</summary>
    public ulong[] GetGpuReferenceSizing(){gpuReferenceSizing??=PassFunction<GpuTopologyFn>("sevk_gpu_scene_reference_sizing");var values=new ulong[7];Check(gpuReferenceSizing(context,values,7),context);return values;}
    GpuTopologyFn gpuHeldMeshes;
    /// <summary>Removed meshes kept because the published GPU scene still lists them: count, bytes.</summary>
    public ulong[] GetGpuHeldMeshes(){gpuHeldMeshes??=PassFunction<GpuTopologyFn>("sevk_gpu_scene_held_meshes");var values=new ulong[2];Check(gpuHeldMeshes(context,values,2),context);return values;}
    public ulong[] GetGpuTopologyCounts(){gpuTopology??=PassFunction<GpuTopologyFn>("sevk_gpu_scene_topology_counts");var counts=new ulong[7];Check(gpuTopology(context,counts,7),context);return counts;}
    public void ClearGpuScene(){gpuClear??=PassFunction<NativeFunctions.ContextFn>("sevk_gpu_scene_clear");Check(gpuClear(context),context);}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuSelectorFn(IntPtr ctx,ulong actor,out NativeGpuOpaqueSelector selector);
    GpuSelectorFn gpuSelector;PassRemoveFn gpuRemove;
    public NativeGpuOpaqueSelector GetGpuSelector(ulong actor){gpuSelector??=PassFunction<GpuSelectorFn>("sevk_gpu_scene_selector");Check(gpuSelector(context,actor,out var selector),context);return selector;}
    public void RemoveGpuResource(uint kind,ulong handle){gpuRemove??=PassFunction<PassRemoveFn>("sevk_gpu_scene_remove");Check(gpuRemove(context,kind,handle),context);}
    public void QueueGpuSceneFrame(ref NativeGpuOpaqueFrame frame,NativeGpuOpaqueView[] views)=>QueueGpuSceneFrame(ref frame,views,views.Length);
    public unsafe void QueueGpuSceneFrame(ref NativeGpuOpaqueFrame frame,NativeGpuOpaqueView[] views,int viewCount){if((uint)viewCount>(uint)views.Length)throw new ArgumentOutOfRangeException(nameof(viewCount));gpuResidentFrame??=PassFunction<GpuRefFrameFn>("sevk_gpu_scene_frame");fixed(NativeGpuOpaqueView* v=views)Check(gpuResidentFrame(context,ref frame,(IntPtr)v,(uint)viewCount),context);}
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]delegate int GpuModelOrderedFn(IntPtr context,IntPtr parts,IntPtr orders,uint count,uint old,out ulong handle);
    GpuModelOrderedFn gpuModelOrdered;
    public ulong RegisterGpuModel(NativePassPart[] parts,bool old)=>RegisterGpuModel(parts,old,null);
    public unsafe ulong RegisterGpuModel(NativePassPart[] parts,bool old,NativeOldPartOrder[] orders){
        if(orders!=null&&orders.Length!=parts.Length)throw new ArgumentException("GPU OLD identity count must match model parts");
        bool ordered=false;if(orders!=null)foreach(var row in orders)ordered|=row.Valid!=0;
        fixed(NativePassPart* p=parts){if(ordered){gpuModelOrdered??=PassFunction<GpuModelOrderedFn>("sevk_gpu_scene_model_ordered");fixed(NativeOldPartOrder* rows=orders){Check(gpuModelOrdered(context,(IntPtr)p,(IntPtr)rows,(uint)parts.Length,old?1u:0u,out ulong handle),context);return handle;}}
            gpuModel??=PassFunction<GpuModelFn>("sevk_gpu_scene_model");Check(gpuModel(context,(IntPtr)p,(uint)parts.Length,old?1u:0u,out ulong result),context);return result;}}
    public unsafe ulong RegisterGpuFamily(float[] thresholds,ulong[] levels){if(levels.Length!=thresholds.Length+1)throw new ArgumentException("GPU family requires every authored LOD");gpuFamily??=PassFunction<GpuFamilyFn>("sevk_gpu_scene_family");fixed(float* t=thresholds)fixed(ulong* l=levels){Check(gpuFamily(context,(IntPtr)t,(uint)thresholds.Length,(IntPtr)l,out ulong handle),context);return handle;}}
    public ulong RegisterGpuSource(byte[] bytes,bool cube){gpuSource??=PassFunction<GpuSourceFn>("sevk_gpu_scene_source");Check(gpuSource(context,bytes,(uint)bytes.Length,cube?1u:0u,out ulong handle),context);return handle;}
    static readonly uint GpuSceneActorSize=(uint)Marshal.SizeOf<NativeGpuSceneActor>();
    public ulong RegisterGpuActor(ref NativeGpuSceneActor actor,NativeGpuOpaqueAppearance[] appearances)=>RegisterGpuActor(ref actor,appearances,appearances.Length);
    public unsafe ulong RegisterGpuActor(ref NativeGpuSceneActor actor,NativeGpuOpaqueAppearance[] appearances,int count){actor.Size=GpuSceneActorSize;actor.AbiVersion=AbiVersion;gpuActor??=PassFunction<GpuActorFn>("sevk_gpu_scene_actor");fixed(NativeGpuOpaqueAppearance* a=appearances){Check(gpuActor(context,ref actor,(IntPtr)a,(uint)count,out ulong handle),context);return handle;}}
    public void UpdateGpuActors(NativeGpuSceneActor[] actors,NativeGpuOpaqueAppearance[] appearances)=>UpdateGpuActors(actors,actors.Length,appearances,appearances.Length);
    // Prefix counts over the scene's reused arrays: no per-frame copies (about 380 updates of 400 bytes a frame on Pertam).
    public unsafe void SetGpuRootPoses(NativeGpuRootPose[] poses,int count){gpuRootPoses??=PassFunction<GpuRootPosesFn>("sevk_gpu_scene_root_poses");fixed(NativeGpuRootPose* p=poses)Check(gpuRootPoses(context,(IntPtr)p,(uint)count),context);}
    public unsafe void UpdateGpuActors(NativeGpuSceneActor[] actors,int count,NativeGpuOpaqueAppearance[] appearances,int appearanceCount){gpuUpdates??=PassFunction<GpuUpdatesFn>("sevk_gpu_scene_updates");for(int i=0;i<count;i++){actors[i].Size=GpuSceneActorSize;actors[i].AbiVersion=AbiVersion;}fixed(NativeGpuSceneActor* a=actors)fixed(NativeGpuOpaqueAppearance* p=appearances)Check(gpuUpdates(context,(IntPtr)a,(uint)count,(IntPtr)p,(uint)appearanceCount),context);}
    public void PublishGpuScene(uint viewCapacity,uint referenceCapacity,uint drawCapacity){gpuPublish??=PassFunction<GpuPublishFn>("sevk_gpu_scene_publish");Check(gpuPublish(context,viewCapacity,referenceCapacity,drawCapacity),context);}
}
