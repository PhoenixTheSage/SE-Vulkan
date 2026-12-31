using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using ClientPlugin.Bootstrap;
using ClientPlugin.Diagnostics;
using ClientPlugin.Platform;
using ClientPlugin.Settings;
using ClientPlugin.Rendering.Content;
using ClientPlugin.Rendering.Interop;
using ClientPlugin.Rendering.Scene;
using ClientPlugin.Rendering.Shaders;
using VRage;
using VRage.FileSystem;
using VRage.Library.Utils;
using VRage.Profiler;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using VRageRender.Profiler;

namespace ClientPlugin.Rendering;

/// <summary>Owns the Vulkan render thread while preserving VRage's pooled frame protocol.</summary>
public sealed partial class MyVulkanRender : IMyRender
{
    // Environment-backed scheduling fields must be read after startup settings.
    static MyVulkanRender() { }
    private sealed class Generated { public int Width, Height; public byte[] Pixels; public ulong Handle; public bool MipMaps, Mask; }
    private readonly MyNullRenderProfiler profiler = new();
    private readonly VulkanRenderStats renderStats = new();
    private readonly NativeProbe probe;
    private readonly Action<MyRenderMessageBase> dispatchMessage;
    private readonly Action<MyUpdateFrame> returnPreFrame;
    private readonly HashSet<MyRenderMessageEnum> pendingWarnings = new();
    private readonly Dictionary<string, Generated> generated = new(StringComparer.Ordinal);
    private NativeBackend backend;
    private VulkanWindowHost host;
    private VulkanScene scene;
    private VulkanParticles particles;
    // Flares and billboards forked over lighting setup and publication; joined before QueueWorld.
    private RenderJobs.Job? effectsJob;
    private void JoinEffects(){var job=effectsJob;if(job==null)return;effectsJob=null;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Billboards)){job.Value.Wait();scene.FinishBillboards();}}
    private VulkanDecals decals;private Vector3D previousParticleCamera;private bool haveParticleCamera;
    private VulkanVoxels voxels;
    private VulkanEnvironment environment;
    private readonly VulkanPostprocess postprocess=new();
    private readonly VulkanProbes probes=new();
    private readonly VulkanResolution resolution=new();
    private NativeSpriteBlit[] mainSprites=Array.Empty<NativeSpriteBlit>();
    private MyRenderSettings renderConfiguration=MyRenderSettings.Default;
    private readonly VulkanFrameRate frameRate = new();
    private RenderPoseHistory cameraHistory;
    private CameraInputGuard cameraGuard;
    private bool cameraRefusalLogged;
    private bool interpolate, cameraBlended;
    private long interpolatedCameraFrames;
    private MatrixD latestCameraView;
    private Vector3D latestCameraPosition;
    private double messageTime, lastUpdateTime, updateArrival;
    private Matrix cameraCullProjection, cameraFarProjection;
    internal int MaximumRefreshHz => host?.MaximumRefreshHz ?? 60;
    private MatrixD cameraWorld=MatrixD.Identity;
    private BoundingFrustumD voxelFrustum,voxelDrawFrustum;private readonly FrustumRing voxelFrusta=new(),voxelDrawFrusta=new();
    private float voxelFar=20000;
    private bool haveCamera;
    private bool cameraSmooth;
    private VulkanSprites sprites;
    private VulkanMedia media;
    internal bool MediaAvailable => media?.Available == true;
    internal bool MediaFailed(uint id) => media?.Failed(id) == true;
    private MyAdapterInfo[] adapters;
    private MyRenderDeviceSettings settings;
    private MatrixD viewProjection = MatrixD.Identity;
    private MatrixD cameraView = MatrixD.Identity;
    private MatrixD cameraProjection = MatrixD.Identity;
    private readonly VulkanShadows shadows = new();
    private Vector3D camera;
    private readonly Scene.VulkanDebugLines debugLines = new();
    private MyEnvironmentLightData light = MyEnvironmentLightData.Default;
    private MyTextureDebugMultipliers textureMultipliers=MyTextureDebugMultipliers.Defaults;
    private bool drawScene, frameOpen, disposed;
    private bool startupEvidence;
    private readonly RenderSessionLog sessionLog;
    private readonly RenderFrameClock animationClock = new();
    private DateTime lastSample;
    // The last message type, formatted only when the host asks (crash reports).
    private volatile int annotation = -1;
    private long gameplayFrame;
    private long lcdPasses;
    private ulong observedMeshDraws, observedSpriteDraws, billboardEvidenceFrame;
    private NativeWorkStats observedWork;
    private long observedSkinUploads, observedRotations, observedLcdPasses, observedDitherDraws, observedActorDraws;
    private long observedBillboards, observedUnsupportedBillboards;
    private MyTimeSpan previousDraw;
    public static MyVulkanRender Active { get; private set; }
    public bool IsSupported => probe.CompatibleDeviceCount > 0;
    public string RootDirectory { get; set; }
    public string RootDirectoryEffects { get; set; }
    public string RootDirectoryDebug { get; set; }
    public MySharedData SharedData { get; } = new();
    public MyTimeSpan CurrentDrawTime { get; set; }
    public MyLog Log => sessionLog?.Log ?? MyLog.Default;
    public FrameProcessStatusEnum FrameProcessStatus { get; private set; }
    public bool MessageProcessingSupported => true;
    public MyViewport MainViewport { get; private set; }
    public Vector2I BackBufferResolution { get; private set; }
    public MyMessageQueue OutputQueue => SharedData.RenderOutputMessageQueue;
    public uint GlobalMessageCounter { get; set; }

    static uint AnisotropySamples(MyTextureAnisoFiltering filtering) => filtering switch
    {
        MyTextureAnisoFiltering.ANISO_4 => 4,
        MyTextureAnisoFiltering.ANISO_8 => 8,
        MyTextureAnisoFiltering.ANISO_16 => 16,
        _ => 1
    };

    private VulkanShaderLibrary startupShaders;

    private MyVulkanRender(NativeProbe probe, RenderSessionLog log)
    { this.probe = probe; sessionLog = log; dispatchMessage = RendererCpuProfiler.Enabled ? ProcessProfiled : Process; returnPreFrame = SharedData.ReturnPreFrame; Active = this; }
    public static bool TryCreate(MyRenderSettings renderSettings, out IMyRender renderer, out string reason)
    {
        renderer = null;
        var session = RenderSessionLog.Open();
        if (session.OpenError != null) VulkanDiagnostics.Failure("Vulkan render log was not created: " + session.OpenError);
        try
        {
            var startup = System.Diagnostics.Stopwatch.StartNew();
            if(Sandbox.Game.MyPerGameSettings.DefaultRenderDeviceSettings?.UseStereoRendering==true)throw new PlatformNotSupportedException("This profile requests stereo rendering; native Vulkan VR submission is unavailable. Use the DX11 profile for stereo.");
            VulkanDiagnostics.Set("Stereo",SubsystemState.Unavailable,"The SE1 desktop profile is mono. Stereo requires native VR host submission and per-eye acceptance.");
            var probe = NativeBackend.Probe(); VulkanDiagnostics.Probe(probe);
            session.Write($"Vulkan startup: native probe completed at {startup.ElapsedMilliseconds} ms");
            if (probe.LoaderApi < 0x00404000 || probe.DeviceApi < 0x00404000 || probe.CompatibleDeviceCount == 0)
                throw new PlatformNotSupportedException("Vulkan 1.4 loader/device and required features unavailable: " + probe.Detail);
            foreach (string file in new[] { "mesh_vs.spv", "mesh_ps.spv", "sprite_vs.spv", "sprite_ps.spv", "shadow_vs.spv", "shadow_ps.spv", "world_compose_ps.spv", "world_shadow_ps.spv", "voxel_copy_ps.spv", "flare_occlusion_cs.spv" })
                if (!File.Exists(Path.Combine(NativeBackend.AssetsRoot, "Shaders", "Compiled", file))) throw new FileNotFoundException("Required Vulkan shader asset missing.", file);
            if(!File.Exists(Path.Combine(NativeBackend.AssetsRoot,"Shaders","Vanilla","Extra","manifest.xml")))throw new FileNotFoundException("Stock world supplemental shaders are missing; rebuild the packaged shader suite.");
            ParticleCpuContract.Check(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(MyFileSystem.ContentPath)),"Bin64","VRage.Render11.dll"));ParticleCpuContract.CheckRuntime();
            session.Write($"Vulkan startup: asset and particle contracts checked at {startup.ElapsedMilliseconds} ms");
            var startupShaders = ShaderSuiteStatus.Preflight(MyFileSystem.ContentPath, MyFileSystem.UserDataPath, session.Write);
            session.Write($"Vulkan startup: preflight completed at {startup.ElapsedMilliseconds} ms");
            session.RenderSettings(renderSettings);
            renderer = new MyVulkanRender(probe, session){renderConfiguration=renderSettings, startupShaders=startupShaders};
            reason = "Vulkan 1.4 preflight passed.";
            VulkanDiagnostics.Set("Shaders", SubsystemState.Ready, "Installed stock shader catalog authenticated; runtime pass readiness is tracked separately.");
            return true;
        }
        catch (Exception error)
        {
            reason = error.Message;
            session.Fail("Vulkan renderer start failed", error);
            VulkanDiagnostics.Failure(reason);
            if (renderer == null) session.Close();
            return false;
        }
    }
    public MyRenderDeviceSettings CreateDevice(MyRenderDeviceSettings? settingsToTry, out MyAdapterInfo[] adaptersList)
    {
        try
        {
            var startup = System.Diagnostics.Stopwatch.StartNew();
            sessionLog?.Write("CreateDeviceInternal");
            settings = settingsToTry.GetValueOrDefault();
            if(settings.UseStereoRendering)throw new NotSupportedException("Native Vulkan stereo presentation is unavailable; restart with DX11.");
            settings.BackBufferWidth = Math.Max(640, settings.BackBufferWidth);
            settings.BackBufferHeight = Math.Max(480, settings.BackBufferHeight);
            settings.AdapterOrdinal = settings.NewAdapterOrdinal = 0;
            if (settings.RefreshRate <= 0) settings.RefreshRate = 60000;
            sessionLog?.DeviceSettings(settings);
            sessionLog?.Write("CreateDeviceInternal validation: enabled=" + BackendRuntime.Configuration.EnableValidation + "; available=" + probe.ValidationAvailable);
            var window = MyRenderProxy.RenderThread?.RenderWindow ?? throw new InvalidOperationException("Game render window has not been created.");
            var handleProperty = window.GetType().GetProperty("Handle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? window.GetType().GetProperty("WindowHandle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            IntPtr handle = handleProperty != null ? (IntPtr)handleProperty.GetValue(window, null) : IntPtr.Zero;
            host = new VulkanWindowHost(handle, settings);
            var output = DisplayPlacement.PresentationSize((int)host.Width, (int)host.Height, settings.BackBufferWidth, settings.BackBufferHeight);
            backend = new NativeBackend(host);
            backend.Create((uint)output.Width, (uint)output.Height, settings.VSync,
                BackendRuntime.Configuration.EnableValidation, Path.Combine(MyFileSystem.UserDataPath, "Storage", "Vulkan", "PipelineCache"), 0, AnisotropySamples(renderConfiguration.User.AnisotropicFiltering));
            sessionLog?.Write($"Vulkan device startup: native device ready at {startup.ElapsedMilliseconds} ms");
            if (settings.WindowMode == MyWindowModeEnum.Fullscreen) EngageExclusiveFullscreen(settings, (uint)output.Width, (uint)output.Height, settings.VSync);
            else backend.ResizeOutput((uint)output.Width, (uint)output.Height, (uint)settings.BackBufferWidth, (uint)settings.BackBufferHeight, settings.VSync);
            var shaders = startupShaders ?? ShaderSuiteStatus.Preflight(MyFileSystem.ContentPath, MyFileSystem.UserDataPath);
            startupShaders = null;
            ShaderSuiteStatus.Initialize(MyFileSystem.ContentPath, backend, shaders, sessionLog == null ? null : sessionLog.Write);
            sessionLog?.Write($"Vulkan device startup: stock pipelines ready at {startup.ElapsedMilliseconds} ms");
            if(!backend.WorldReady)throw new InvalidOperationException("Stock world pipeline initialization failed: "+(ShaderSuiteStatus.LastFailure??"the matching shader catalog was unavailable"));
            scene = new VulkanScene(backend);scene.InitializeStockOldIdentities(renderConfiguration.UseGeometryArrayTextures);particles=new VulkanParticles(backend,scene,SharedData);decals=new VulkanDecals(backend,scene);scene.HasEntityDecals=decals.HasEntityDecals; voxels=new VulkanVoxels(backend,scene.TextureCache,JoinLaunch); environment=new VulkanEnvironment(backend,scene); sprites = new VulkanSprites(scene.TextureCache);
            scene.CascadeMaskFor=shadows.CascadeMask;voxels.CascadeMaskFor=shadows.CascadeMask;
            scene.ShadowSystem=shadows;
            scene.ContentFailed += (path, error) => VulkanDiagnostics.Failure("Content " + path + ": " + error.Message);
            sprites.Warning += VulkanDiagnostics.Failure;
            BackBufferResolution = new Vector2I(settings.BackBufferWidth, settings.BackBufferHeight);
            MainViewport = new MyViewport(settings.BackBufferWidth, settings.BackBufferHeight);
            adapters = new[] { new MyAdapterInfo { Name = probe.DeviceName + " (Vulkan 1.4)", DeviceName = "Vulkan", Description = probe.DeviceName,
                IsDx11Supported = true, IsOutputAttached = true, Has512MBRam = true, MaxTextureSize = 16384,
                DesktopResolution = new Vector2I(host.DesktopBounds.Width, host.DesktopBounds.Height), DesktopBounds = host.DesktopBounds,
                SupportedDisplayModes = host.SupportedDisplayModes } };
            adaptersList = adapters;
            sessionLog?.Write("CreateDeviceInternal device create");
            sessionLog?.Write("CreateDeviceInternal swapchain initialize");
            sessionLog?.DeviceReady(settings, "Vulkan device: '" + (probe.DeviceName ?? "unknown") + "', loader " + VulkanDiagnostics.Version(probe.LoaderApi) + ", device " + VulkanDiagnostics.Version(probe.DeviceApi));
            VulkanDiagnostics.Set("Presentation", SubsystemState.Ready, "Native surface and Vulkan device created; awaiting submitted frames.");
            VulkanDiagnostics.Set("Resources", SubsystemState.Ready, "VMA allocator, copied staging uploads and timeline retirement.");
            foreach (string system in new[] { "Sprites and clipping", "Fonts", "Models and materials", "Actors and instancing", "Character skinning", "RenderDirect animations", "Skybox", "Sun and ambient lighting", "Local lighting", "Cascaded shadows", "Fixed exposure tone mapping", "Construction dithering", "Billboards", "LCD targets", "Screenshot readback" })
                VulkanDiagnostics.Set(system, SubsystemState.Ready, "Implementation online; awaiting observed frames and live visual acceptance.");
            media = new VulkanMedia(backend, scene.TextureCache, sprites);
            if (FrameSplit)
            {
                // The split needs the Apply-order scene update; verify mode compares Build's copies with live state,
                // which moves on under a concurrent Apply, so it is single-thread only.
                VulkanScene.ApplyBuildOrderEnabled = true; VulkanScene.FramePacketVerifyEnabled = false;
                scene.FrameSplit = true; voxels.LatchedMessages = true; debugLines.Latched = true;
                buildThread = new FrameBuildThread();
                sessionLog?.Write("Frame split: Build runs on its own thread (SE_VULKAN_FRAME_SPLIT=1).");
                if (BuildStages)
                {
                    // Stage B needs stage A's captured inputs and its own emission; native snapshots the pass scene at
                    // QueueWorld and opens upload batches on demand.
                    scene.BuildCaptureEnabled = true; backend.EmissionRotateEnabled = true; backend.SetBuildStages(true);
                    // Model batches and bulk models keep per-frame state on the backend that stage B's QueueWorld reads.
                    backend.ModelBatchingEnabled = false; backend.BulkModelsEnabled = false;
                    backend.StageReportHook = () => { var launch = reportingLaunch; if (launch != null) ReportQueued(launch); };
                    launchThread = new FrameBuildThread("Vulkan frame launch", "SE_VULKAN_LAUNCH_CPU", 2);
                    sessionLog?.Write("Build stages: stage B (launch) runs on its own thread (SE_VULKAN_BUILD_STAGES=2).");
                }
            }
            VulkanDiagnostics.Set("Creative fixture acceptance", SubsystemState.Unavailable, "Requires live controlled-scene comparison, HUD/LCD verification and Vulkan capture.");
            return settings;
        }
        catch (Exception error)
        {
            sessionLog?.Fail("CreateDevice failed: Regular exception occurred", error);
            BackendRuntime.FailStartup("Vulkan device activation failed: " + error.Message);
            DisposeDevice();
            throw;
        }
    }
    public void DisposeDevice()
    {
        if (disposed) return; disposed = true;
        startupShaders = null;
        frameRate.Restore();
        try { try { buildThread?.Dispose(); buildThread = null; launchThread?.Dispose(); launchThread = null; host?.RestoreDisplayMode(); media?.Dispose(); particles?.Dispose();environment?.Dispose(); voxels?.Dispose(); scene?.Dispose(); } finally { backend?.Dispose(); } }
        catch (Exception error) { BackendRuntime.FailStartup("Vulkan shutdown failed: " + error.Message); throw; }
        finally { try { sessionLog?.Close(); } catch { } BackendRuntime.EndSession(); if (Active == this) Active = null; }
    }
    public long GetAvailableTextureMemory() => 512L * 1024 * 1024; // Conservative upload budget until memory-budget telemetry is exposed.
    public bool SettingsChanged(MyRenderDeviceSettings value) => !settings.Equals(ref value);
    public void ApplySettings(MyRenderDeviceSettings value)
    {
        if (value.AdapterOrdinal != settings.AdapterOrdinal || value.UseStereoRendering) throw new NotSupportedException("Adapter and stereo changes require supported Vulkan capabilities.");
        JoinBuild();
        sessionLog?.Apply(value);
        host.ApplySettings(value); settings = value;
        var output = DisplayPlacement.PresentationSize((int)host.Width, (int)host.Height, value.BackBufferWidth, value.BackBufferHeight);
        EngageExclusiveFullscreen(value, (uint)output.Width, (uint)output.Height, value.VSync);
        BackBufferResolution = new Vector2I(value.BackBufferWidth, value.BackBufferHeight); MainViewport = new MyViewport(value.BackBufferWidth, value.BackBufferHeight);
        var presented = backend.GetStats();
        sessionLog?.Write("Window client: " + host.Width + "x" + host.Height + "; swapchain " + presented.Width + "x" + presented.Height);
        sessionLog?.Screen(BackBufferResolution.X, BackBufferResolution.Y);
    }
    // Same route as DX11 (MyRender11 hands the message to MyRenderThread.SwitchSettings): the render thread records the
    // settings as CurrentSettings, then calls ApplySettings and raises SizeChanged, which updates the game's screen size.
    // Applying directly left CurrentSettings at the launch mode, so after Fullscreen -> Window the game form still
    // minimized on focus loss (MyGameForm WM_ACTIVATE checks CurrentSettings.WindowMode == Fullscreen).
    private void SwitchDeviceSettings(MyRenderDeviceSettings value)
    {
        var thread = MyRenderProxy.RenderThread;
        if (thread != null) { thread.SwitchSettings(value); return; }
        // No game render thread (tests): apply now and publish the size the thread would have.
        ApplySettings(value);
        PublishScreenSize(value.BackBufferWidth, value.BackBufferHeight);
    }
    public void EnqueueMessage(MyRenderMessageBase message, bool limitMaxQueueSize)
    {
        if (disposed) { message.Dispose(); return; }
        if (Thread.CurrentThread == MyRenderProxy.RenderSystemThread) SharedData.MessagesForNextFrame.RenderInput.Enqueue(message);
        else SharedData.CurrentUpdateFrame.RenderInput.Enqueue(message);
    }
    public void EnqueueOutputMessage(MyRenderMessageBase message) => OutputQueue.Enqueue(message);
    public MyRenderProfiler GetRenderProfiler() => profiler;
    // Opt-in scheduling policies (P95 tails were broad slowdowns of every phase, not GC; see the attribution doc):
    // SE_VULKAN_RENDER_PRIORITY=high sets the game's own RenderThreadHighPriority, which MyRenderThread applies
    // (Highest) at the start of each frame; SE_VULKAN_GC_LATENCY=sustained selects SustainedLowLatency once.
    static readonly bool RenderPriorityHigh=Environment.GetEnvironmentVariable("SE_VULKAN_RENDER_PRIORITY")=="high";
    static readonly bool GcSustained=Environment.GetEnvironmentVariable("SE_VULKAN_GC_LATENCY")=="sustained";
    static bool gcApplied;
    static void ApplyThreadPolicies()
    {
        if(RenderPriorityHigh&&!MyRenderProxy.Settings.RenderThreadHighPriority)MyRenderProxy.Settings.RenderThreadHighPriority=true;
        if(GcSustained&&!gcApplied){gcApplied=true;System.Runtime.GCSettings.LatencyMode=System.Runtime.GCLatencyMode.SustainedLowLatency;}
    }
    // Phase 4 frame split, milestone 1: Draw is Apply (message intake, camera and settings, particles and decals,
    // the scene update, billboard collection) and Build (shadow fit, traversal, voxels and flares, lighting setup,
    // publication, QueueWorld, frame slot and sprites). Build reads the FramePacket and the scene's latched inputs,
    // never what message processing rewrites. Both run here, back to back, on the render thread.
    bool uploadsOpen,particleCameraReset;
    // Phase 4 frame split, milestone 6: SE_VULKAN_FRAME_SPLIT=1 runs Build(N) and its submission (RaiseFrame,
    // EndFrameAsync) on a dedicated build thread while this thread returns to the game and runs Apply(N+1). Draw(N+1)
    // is Apply, join Build(N), publish its visible set, hand off, launch Build(N+1). A frame with a screenshot request
    // is built here and submitted by Present, so the readback holds it. Messages that touch Build state (unload,
    // device and render settings) join first. Off, Draw runs Apply and Build back to back here, as before.
    static readonly bool FrameSplit=Environment.GetEnvironmentVariable("SE_VULKAN_FRAME_SPLIT")=="1";
    FrameBuildThread buildThread;
    bool presentHere;
    // Plan 3 milestone 5: SE_VULKAN_BUILD_STAGES=2 (with the split) splits Build in two. The build thread runs stage A
    // (BuildFrame through publication and the world constants) of frame N+1 while the launch thread runs stage B
    // (LaunchFrame, SubmitFrame) of frame N. Stage A(N+1) runs alongside stage B(N)'s QueueWorld: native holds stage
    // A's first scene-changing call (and its pass-frame clear) until stage B reports the world queued (stage gate), since
    // queue_world takes the recording's pass snapshot and emits the cells. A frame that captures nothing, or follows
    // one, waits for the report here instead (launchedStages/queuedStages).
    static readonly bool BuildStages=FrameSplit&&Environment.GetEnvironmentVariable("SE_VULKAN_BUILD_STAGES")=="2";
    FrameBuildThread launchThread;
    // SE_VULKAN_STAGE_GATE=1: the native stage gate above, so stage A overlaps stage B's QueueWorld. Off by default:
    // waiting for stage B's report at stage A's start measured faster (4.32-4.36 against 4.50 ms, batch 118); the
    // overlap adds CPU contention and moves stage A's waits to its feedback reads.
    static readonly bool StageGateEnabled=Environment.GetEnvironmentVariable("SE_VULKAN_STAGE_GATE")=="1";
    readonly object stageHandoff=new();long launchedStages,queuedStages;bool lastLaunchCaptured;LaunchRecord reportingLaunch;
    void WaitStageQueued(){lock(stageHandoff){while(queuedStages<launchedStages)Monitor.Wait(stageHandoff);}}
    // Once per record, right after QueueWorld (or wherever stage B ends first).
    void ReportQueued(LaunchRecord launch)
    {
        if(launch.Reported)return;launch.Reported=true;
        try{if(launch.Captured)backend.StageQueued();}
        finally{if(launch.Launched)lock(stageHandoff){queuedStages++;Monitor.PulseAll(stageHandoff);}}
    }
    // Guest frames: stage A's scene and preparation callbacks and stage B's open frame (BeginFrame through
    // EndFrameAsync, which raises the frame callback) exclude each other. A guest callback in stage A that holds its own
    // lock and calls native would otherwise wait at the frame gate for stage B, whose frame callback waits for that lock.
    // It also keeps guest callbacks from the two stages from running at once.
    readonly SemaphoreSlim guestFrames=new(1,1);bool guestFramesHeld;
    readonly struct GuestSection:IDisposable{readonly SemaphoreSlim held;internal GuestSection(SemaphoreSlim gate,RendererCpuProfiler.Phase phase){held=gate;if(gate!=null)using(RendererCpuProfiler.Measure(phase))gate.Wait();}public void Dispose()=>held?.Release();}
    GuestSection StageAGuests(RendererCpuProfiler.Phase phase)=>new(BuildStages?guestFrames:null,phase);
    void HoldGuestFrames(){if(!BuildStages||guestFramesHeld)return;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GuestFrameGate))guestFrames.Wait();guestFramesHeld=true;}
    void ReleaseGuestFrames(){if(!guestFramesHeld)return;guestFramesHeld=false;guestFrames.Release();}
    // Every frame thread idle (unload, settings, frames built here). The build thread first: it may launch a stage B.
    void JoinBuild(){JoinBuildThread();JoinLaunch();}
    void JoinBuildThread(){if(buildThread==null||!buildThread.InFlight)return;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.BuildJoin))buildThread.Join();}
    void JoinLaunch(){if(launchThread==null||!launchThread.InFlight)return;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.LaunchJoin))launchThread.Join();}
    void Handoff(FramePacket frame)
    {
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Handoff)){
        if(frame.DrawScene&&frame.ApplyBuildOrder)scene.LatchFrame();
        // Stage B(N) may still draw released models and closed videos: release them once it finishes (rare).
        if(launchThread!=null&&(scene.HasModelReleases||(media?.HasRemovals??false)))JoinLaunch();
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.HandoffLatches)){sprites.LatchMain();particles.LatchQueue();decals.LatchPackets();postprocess.Latch();probes.Latch();shadows.Latch();environment.Latch();media?.FlushRemovals();
            if(FrameSplit){voxels.LatchMessages();debugLines.Latch();scene.FlushModelReleases();}}
        }
    }
    void DrawSplit(bool draw)
    {
        FrameProfiler.BeginDraw();
        RendererCpuProfiler.BeginFrame();
        ApplyThreadPolicies();
        presentHere=false;
        ReflexFrameHooks.FrameScope reflexFrame=null;
        try
        {
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Draw))
            {
                if(ReflexFrameHooks.Connected)reflexFrame=ReflexFrameHooks.Begin(backend,SharedData,draw&&host.CanPresent,JoinBuild);
                var frame=ApplyFrame(draw,reflexFrame);
                JoinBuildThread();
                // Serial section: neither thread builds from the join to the launch, so only what the launch needs
                // runs here. Build(N)'s visible set swaps out and is published after the launch.
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.SplitSerial))
                {
                    (frameVisible,publishedVisible)=(publishedVisible,frameVisible);
                    if(frame==null){JoinLaunch();presentHere=true;PublishVisible(publishedVisible);return;}
                    Handoff(frame);
                    // Once a second, with Build joined: its native reads may wait for the recording in flight.
                    SampleDiagnostics();
                    if(captures.Count>0){JoinLaunch();presentHere=true;PublishVisible(publishedVisible);PrepareCaptures(frame.DrawScene);backend.BeginUploads();uploadsOpen=true;BuildFrame(frame);reflexFrame?.Produced();return;}
                    var laps=FrameProfiler.Current;FrameProfiler.Detach();
                    var cpuSequence=RendererCpuProfiler.ReserveWorker();
                    buildThread.Launch(()=>BuildOnThread(frame,laps,cpuSequence));
                }
                PublishVisible(publishedVisible);
                reflexFrame?.Produced();
            }
        }
        catch (Exception error) { Fatal(error); throw; }
        finally { reflexFrame?.Dispose();if(!presentHere)RendererCpuProfiler.EndFrame(); }
    }
    void BuildOnThread(FramePacket frame,FrameProfiler.Frame laps,long cpuSequence)
    {
        using var reflexOutput=backend.BindReflexOutput(frame.ReflexOutput);
        FrameProfiler.Adopt(laps);RendererCpuProfiler.BeginWorker(cpuSequence,build:true);
        // Build loads textures synchronously, as on one thread (voxel materials need them at once).
        scene.TextureCache.BindLoaderThread();
        try{
            if(BuildStages){BuildStaged(frame);return;}
            try{backend.BeginUploads();uploadsOpen=true;BuildFrame(frame);SubmitFrame(frame.DrawScene,false);}
            catch(Exception error){FrameThreadFailed("build",error);throw;}}
        finally{RendererCpuProfiler.EndWorker();FrameProfiler.Detach();}
    }
    // Build thread, two stages: stage A(N+1) here, then stage B(N+1) handed to the launch thread once B(N) is done.
    // Uploads need no BeginUploads: native opens a batch on the first upload, and stage B's EndUploads submits it.
    void BuildStaged(FramePacket frame)
    {
        bool nativeGate=StageGateEnabled&&lastLaunchCaptured&&frame.DrawScene&&backend.WorldReady&&scene.BuildCaptureEnabled;
        if(!nativeGate)using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.StageGate))WaitStageQueued();
        LaunchRecord record;
        // Stage A often fails because stage B(N) did: report that error, which came first.
        try{record=StageA(frame);}catch{JoinLaunch();throw;}
        DebugSpin(DebugSpinA);JoinLaunch();FetchWantedDiagnostics();
        record.Launched=true;lastLaunchCaptured=record.Captured;lock(stageHandoff)launchedStages++;
        var laps=FrameProfiler.Current;FrameProfiler.Detach();
        var cpuSequence=RendererCpuProfiler.ReserveWorker();
        launchThread.Launch(()=>LaunchOnThread(record,laps,cpuSequence));
    }
    void LaunchOnThread(LaunchRecord record,FrameProfiler.Frame laps,long cpuSequence)
    {
        using var reflexOutput=backend.BindReflexOutput(record.ReflexOutput);
        FrameProfiler.Adopt(laps);RendererCpuProfiler.BeginWorker(cpuSequence,build:false);
        // SubmitFrame (guest frame callback, recording) also reads the record's emission: stage A has moved on.
        // LaunchFrame reports the world queued right after QueueWorld; the report here only covers an earlier failure.
        try{using(backend.BindEmission(record.Emission)){LaunchFrame(record);DebugFailLaunch(record.WorldQueued);SubmitFrame(record.DrawScene,false);}}
        catch(Exception error){FrameThreadFailed("launch",error);throw;}
        finally{try{ReportQueued(record);}finally{ReleaseGuestFrames();RendererCpuProfiler.EndWorker();FrameProfiler.Detach();}}
    }
    // A frame thread's error reaches the render thread only when that thread is joined, and the join can sit behind native
    // calls that wait for the failed frame to close. Log it at once and drop the frame.
    void FrameThreadFailed(string stage,Exception error)
    {
        sessionLog?.Fail("Frame "+stage+" failed: "+error.Message,error);
        backend.AbandonFrame();
    }
    public void Draw(bool draw = true)
    {
        if(FrameSplit){DrawSplit(draw);return;}
        FrameProfiler.BeginDraw();
        RendererCpuProfiler.BeginFrame();
        ApplyThreadPolicies();
        using var drawProfile=RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Draw);
        ReflexFrameHooks.FrameScope reflexFrame=null;
        try
        {
            if(ReflexFrameHooks.Connected)reflexFrame=ReflexFrameHooks.Begin(backend,SharedData,draw&&host.CanPresent,JoinBuild);
            backend.BeginUploads();uploadsOpen=true;
            FramePacket frame;
            try{frame=ApplyFrame(draw,reflexFrame);}
            catch{EndOpenUploads();throw;}
            if(frame==null){EndOpenUploads();return;}
            Handoff(frame);
            if(captures.Count>0)PrepareCaptures(frame.DrawScene);
            BuildFrame(frame);
            PublishVisible(frameVisible);
            reflexFrame?.Produced();
        }
        catch (Exception error) { Fatal(error); throw; }
        finally { reflexFrame?.Dispose(); }
    }
    // The objects Build saw this frame, published to the game's visible set (committed by AfterRender) at the hand-off.
    // Split: Build fills frameVisible while the render thread publishes the previous Build's set (publishedVisible).
    HashSet<uint> frameVisible=new(),publishedVisible=new();
    void PublishVisible(HashSet<uint> set){var write=SharedData.VisibleObjects.Write;foreach(uint id in set)write.Add(id);set.Clear();}
    void EndOpenUploads(){if(!uploadsOpen)return;uploadsOpen=false;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.EndUploads))backend.EndUploads();}
    // Apply: everything that consumes the game's update frame. Returns the frame for Build, or null when nothing is drawn.
    readonly FramePacket[] framePackets=new FramePacket[4];int framePacketIndex;
    FramePacket ApplyFrame(bool draw, ReflexFrameHooks.FrameScope reflexFrame)
    {
        host.UpdateMonitor(); WatchExclusiveFullscreen();
        frameRate.Apply(Config.Current.RenderFrameRate, MaximumRefreshHz);
        bool smooth = Config.Current.InterpolateMotion && !Sandbox.MySandboxGame.IsPaused;
        if (interpolate != smooth)
        {
            cameraHistory = default;
            scene.ResetMotion();
        }
        interpolate = smooth;
        sprites.BeginFrame(); sprites.DrawTimeSeconds = CurrentDrawTime.Seconds; drawScene = false;
        scene.TextureCache.BindOwnerThread(); scene.TextureCache.DrainPendingLoads(); media?.Poll();
        environment.ApplyTime=CurrentDrawTime.Seconds; environment.ApplyGameplayFrame=gameplayFrame;
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Messages))ProcessMessages(draw);
        if (!haveCamera && cameraGuard.Holding) drawScene = false; // no valid camera yet to draw the world from
        double elapsed = CurrentDrawTime.Seconds - updateArrival;
        scene.SampleMotion(interpolate && draw && drawScene, lastUpdateTime, elapsed);
        if (haveCamera)
        {
            var pose = cameraHistory.Sample(interpolate && draw && drawScene ? lastUpdateTime : 0, elapsed, out bool blended);
            if (blended || cameraBlended)
            {
                SetCameraView(blended ? MatrixD.Invert(pose) : latestCameraView,
                    blended ? pose.Translation : latestCameraPosition);
                scene.SetCameraFrustums(camera, voxelFrustum, voxelDrawFrustum);
            }
            cameraBlended = blended;
            if (blended) interpolatedCameraFrames++;
        }
        FrameProfiler.Lap(FrameProfiler.Section.Messages);
        // Loading transitions may normalize the not-yet-populated sun vector.
        // Keep GPU constants finite until the next environment update arrives.
        if(!light.SunLightDirection.IsValid() || light.SunLightDirection.LengthSquared()<1e-8f)light.SunLightDirection=Vector3.Forward;
        float animationDelta = animationClock.Sample();if(particles.Paused)animationDelta=0;
        // The loading screen stays at 100% until each clipmap raises Loaded. That counter only advances inside
        // Clipmap.Update, and stock runs it even while DrawScene is deferred: with no frame to build, the clipmap
        // update runs here; otherwise it runs at the start of Build (voxels are Build state).
        if (!draw || !host.CanPresent) { JoinBuild(); if(FrameSplit)voxels.LatchMessages(); UpdateVoxels(haveCamera,cameraWorld,voxelFrustum,voxelFar,cameraSmooth,renderConfiguration.User.VoxelTextureQuality); return null; }
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Particles)){
        if (drawScene)
        {
            var next=scene.Next;next.HighlightSepia=postprocess.AppliedSettings.Data.SepiaStrength;next.ProbeDrawDistance=probes.AppliedSettings.DrawDistance;next.RenderSettings=renderConfiguration;next.ShadowSettings=shadows.AppliedSettings.Data;next.ShadowDrawDistance=shadows.DrawDistance;scene.SetCamera(camera, CurrentDrawTime, animationDelta);using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.ParticleDraw))particles.Draw(camera,animationDelta,renderConfiguration);using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.DecalDraw))decals.Draw(camera,CurrentDrawTime.Seconds,gameplayFrame,(int)renderConfiguration.User.ParticleQuality);
        }
        FrameProfiler.Lap(FrameProfiler.Section.Particles);
        }
        bool applyBuildOrder=VulkanScene.ApplyBuildOrderEnabled;float probeAmbient=0;
        if (drawScene&&applyBuildOrder)
        {
            scene.UpdateScene();
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Billboards))scene.CollectBillboards(SharedData);
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.ProbeAmbient))probeAmbient=scene.GatherProbeAmbient(light.AmbientLightsGatherRadius,probes.AppliedSettings);
        }
        reflexFrame?.Validate();
        // A packet from a ring instead of a new one per frame: Apply fills every field, and at most two frames are in flight
        // (one in Build, one in Apply) against the ring's four.
        var frame=framePackets[framePacketIndex=(framePacketIndex+1)&3]??=new FramePacket();
        frame.ReflexOutput=backend.CurrentReflexOutput;frame.DrawScene=drawScene;frame.ApplyBuildOrder=applyBuildOrder;frame.Camera=camera;frame.CameraView=cameraView;frame.CameraProjection=cameraProjection;frame.ViewProjection=viewProjection;frame.VoxelDrawFrustum=voxelDrawFrustum;frame.Light=light;frame.TextureMultipliers=textureMultipliers;frame.RenderConfiguration=renderConfiguration;frame.DeviceSettings=settings;frame.BackBuffer=BackBufferResolution;frame.PostProcessingEnabled=Sandbox.Engine.Platform.VideoMode.MyVideoSettingsManager.CurrentGraphicsSettings.PostProcessingEnabled;frame.GameplayFrame=gameplayFrame;frame.DrawTime=CurrentDrawTime;frame.AnimationDelta=animationDelta;frame.ProbeAmbient=probeAmbient;frame.HaveCamera=haveCamera;frame.CameraSmooth=cameraSmooth;frame.CameraWorld=cameraWorld;frame.VoxelFrustum=voxelFrustum;frame.VoxelFar=voxelFar;frame.ResetParticleCamera=particleCameraReset;
        particleCameraReset=false;
        // The stats overlay joins this frame's sprite batch (it reads the profiler and game stats only).
        renderStats.Draw(sprites, BackBufferResolution.X);
        return frame;
    }
    void UpdateVoxels(bool haveCamera,MatrixD cameraWorld,BoundingFrustumD voxelFrustum,float voxelFar,bool cameraSmooth,MyTextureQuality textureQuality)
    {
        voxels.BindOwnerThread();
        voxels.Materials.SetQuality(textureQuality);
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Clipmaps)){voxels.FlushMessages();if(haveCamera)voxels.Update(cameraWorld,voxelFrustum,voxelFar,cameraSmooth);}
        FrameProfiler.Lap(FrameProfiler.Section.Clipmaps);
    }
    // Build: the frame from its packet and the scene's latched inputs, through the native frame slot and sprites.
    void BuildFrame(FramePacket frame)=>LaunchFrame(StageA(frame));
    // Critical-path probes (diagnostic): SE_VULKAN_DEBUG_SPIN_A_US busy-waits at the end of stage A, _B_US in stage B
    // right after its upload batch closes (where it has waited out the previous recording). A stage on the frame's
    // critical path passes the delay straight into the frame time; one with slack absorbs it.
    static long SpinTicks(string name)=>long.TryParse(System.Environment.GetEnvironmentVariable(name),out long us)&&us>0?us*System.Diagnostics.Stopwatch.Frequency/1000000:0;
    static readonly long DebugSpinA=SpinTicks("SE_VULKAN_DEBUG_SPIN_A_US"),DebugSpinB=SpinTicks("SE_VULKAN_DEBUG_SPIN_B_US");
    // Fault switches (diagnostic): SE_VULKAN_DEBUG_LAUNCH_FAIL=N throws in the Nth world frame's launch after its native
    // frame opened. SE_VULKAN_DEBUG_RECORD_FAIL=N fails the Nth pipelined recording natively (renderer.cpp).
    static readonly long DebugLaunchFail=long.TryParse(Environment.GetEnvironmentVariable("SE_VULKAN_DEBUG_LAUNCH_FAIL"),out long launchFail)?launchFail:0;
    long debugLaunches;
    void DebugFailLaunch(bool world){if(DebugLaunchFail>0&&world&&frameOpen&&++debugLaunches==DebugLaunchFail)throw new InvalidOperationException("SE_VULKAN_DEBUG_LAUNCH_FAIL: deliberate launch failure.");}
    static void DebugSpin(long ticks){if(ticks==0)return;long end=System.Diagnostics.Stopwatch.GetTimestamp()+ticks;while(System.Diagnostics.Stopwatch.GetTimestamp()<end){}}
    // Stage A ("scene"): through publication and the world constants; returns stage B's record.
    static readonly bool ProfileNativeStages=System.Environment.GetEnvironmentVariable("SE_VULKAN_CRITICAL_PROFILE")=="1";
    // Every n-th frame sampled (SE_VULKAN_CRITICAL_STRIDE, 1-1024, default 8); 1 lets the slow-recording list see every frame.
    static readonly uint CriticalStride=uint.TryParse(System.Environment.GetEnvironmentVariable("SE_VULKAN_CRITICAL_STRIDE"),out var stride)&&stride>=1&&stride<=1024?stride:8u;
    LaunchRecord StageA(FramePacket frame)
    {
        using var reflexOutput=backend.BindReflexOutput(frame.ReflexOutput);
        if(!ProfileNativeStages)return BuildStage(frame);
        ulong ticket=backend.BeginCriticalBuild(CriticalStride);
        try {
            var record=BuildStage(frame);
            record.CriticalTicket=ticket;
            backend.EndCriticalBuild(ticket);
            return record;
        } catch {backend.EndCriticalLaunch(ticket);throw;}
    }
    LaunchRecord BuildStage(FramePacket frame)
    {
        bool drawScene=frame.DrawScene;var camera=frame.Camera;var cameraView=frame.CameraView;var cameraProjection=frame.CameraProjection;var viewProjection=frame.ViewProjection;
        var light=frame.Light;var renderConfiguration=frame.RenderConfiguration;float animationDelta=frame.AnimationDelta;var drawTime=frame.DrawTime;var backBuffer=frame.BackBuffer;
        if(frame.ResetParticleCamera)haveParticleCamera=false;
        var launch=NextLaunch();launch.DrawScene=drawScene;launch.ReflexOutput=frame.ReflexOutput;
        if(drawScene)scene.BeginBuild();
        try
        {
            try
            {
            // Plan 3 census phases: 1 = stage A (scene), 2 = publication, 3 = queue and launch.
            backend.SetCensusPhase(1);
            capturing=launch.Captured=drawScene&&backend.WorldReady&&scene.BuildCaptureEnabled;if(capturing)backend.SetBuildCapture(true);
            // A stage A that does not capture (no scene drawn: load, unload) issues its world clear and commits directly.
            // Stage B(N) reports queued before its transparency, decal, highlight and exclusion queues, which go to the
            // active submission; the clear would switch it under them ("invalid highlight draw N/0"). Wait for B(N).
            else if(BuildStages)JoinLaunch();
            // Packet collection belongs to Build; the particle and decal output Apply produced joins it here.
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.BuildPrologue)){
            backend.CameraPosition = camera;
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.PrologueCollection))backend.BeginPacketCollection();
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.PrologueSubmit)){particles.SubmitQueued();decals.SubmitPackets();}
            }
            UpdateVoxels(frame.HaveCamera,frame.CameraWorld,frame.VoxelFrustum,frame.VoxelFar,frame.CameraSmooth,renderConfiguration.User.VoxelTextureQuality);
            // The occlusion revision follows this frame's voxel changes (the update above).
            if(drawScene)scene.Next.ExternalDepthRevision=scene.ExternalDepthRevision=voxels.MeshUpdates+voxels.LodChanges;
            // Everything the ray scene is made of was latched with the frame or updated just above. A guest section below waits for the
            // previous frame's ray tenant, so capturing here lets the two run side by side instead of one after the other.
            bool raysFirst=drawScene&&frame.ApplyBuildOrder;
            if(raysFirst)using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.RayScene))launch.RayFrame=scene.BuildRayScene(voxels);
            var worldResolution=resolution.Update(backend,frame.DeviceSettings,renderConfiguration,drawScene,animationDelta*1000);
            GuestBridge.BeginScene(backend,scene);GuestBridge.SetPostprocess(postprocess);
            // The guest view clip follows the frame being built (it was set during message intake).
            if(frame.HaveCamera&&frame.VoxelFar!=lastViewClip){lastViewClip=frame.VoxelFar;GuestBridge.SetViewClip(frame.VoxelFar);}
            if(drawScene)using(StageAGuests(RendererCpuProfiler.Phase.GuestSceneGate))using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GuestScene))BackendRuntime.RaiseScene(new[]{camera.X,camera.Y,camera.Z},
                new[]{-light.SunLightDirection.X,-light.SunLightDirection.Y,-light.SunLightDirection.Z});
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.ShadowFit)){
            if (drawScene) shadows.Update(backend, cameraView, light.SunLightDirection,renderConfiguration,cameraProjection,camera);
            else backend.SetShadowCascades(Array.Empty<float>(), Array.Empty<float>());
            }
            // Voxel plan-ahead overlaps the actor traversal; its inputs are final once the shadows are fitted.
            if (drawScene) { voxels.Foliage.Distance=renderConfiguration.User.GrassDrawDistance; voxels.Foliage.Density=renderConfiguration.User.GrassDensityFactor; voxels.ProbeDrawDistance=probes.Settings.DrawDistance; voxels.ShadowDrawDistance=shadows.DrawDistance; if(VoxelObjectConstants.Enabled)voxels.BeginPlan(camera,frame.VoxelDrawFrustum); }
            FrameProfiler.Lap(FrameProfiler.Section.Shadows);
            if (drawScene) {scene.ShadowDrawDistance=shadows.DrawDistance;
                scene.PrepareInputs??=()=>{var plan=probes.Plan(backend,buildCamera,buildLight.SkipIBLevels,(float)buildDrawTime.Seconds);return (plan.Projections,backend.ProbeFaceMask(plan.Flags));};
                buildCamera=camera;buildLight=light;buildDrawTime=drawTime;
                if(frame.ApplyBuildOrder)scene.BuildScene(backend);else scene.UpdateAndBuild(backend);
                if(VulkanScene.OverlapPublicationEnabled){if(backend.WorldReady)using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Scene))scene.BeginNativePassPublication();}
                // Start the native pass preparation now, from the probe plan; publication checks it.
                else if(backend.WorldReady&&scene.EarlyPassPrepareEnabled){var probePlan=probes.Plan(backend,camera,light.SkipIBLevels,(float)drawTime.Seconds);scene.BeginNativePassPrepare(probePlan.Projections,backend.ProbeFaceMask(probePlan.Flags));scene.BeginCellPrepare();}}
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.VoxelsAndBillboards)){
            if (drawScene)
            {
                voxels.Foliage.Distance=renderConfiguration.User.GrassDrawDistance; voxels.Foliage.Density=renderConfiguration.User.GrassDensityFactor;
                voxels.ProbeDrawDistance=probes.Settings.DrawDistance;voxels.ShadowDrawDistance=shadows.DrawDistance;voxels.SpotShadows=scene.SpotShadowsActive;voxels.Draw(camera,frame.VoxelDrawFrustum,frameVisible);MatrixD flareProjection=cameraProjection;flareProjection.M33=flareProjection.M34-flareProjection.M33;flareProjection.M43=flareProjection.M44-flareProjection.M43;if(VulkanScene.EffectsAheadEnabled){if(!frame.ApplyBuildOrder)scene.CollectBillboards(SharedData);var flareView=cameraView;int flareWidth=backBuffer.X,flareHeight=backBuffer.Y;float flareIntensity=renderConfiguration.FlaresIntensity;effectsJob=RenderJobs.Start(()=>scene.DrawFlaresAndBillboardsAhead(flareView,flareProjection,flareWidth,flareHeight,flareIntensity));}
                else{using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Flares))scene.DrawFlares(cameraView,flareProjection,backBuffer.X,backBuffer.Y,renderConfiguration.FlaresIntensity); using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Billboards))if(frame.ApplyBuildOrder)scene.DrawCollectedBillboards();else scene.DrawBillboards(SharedData);} if(!scene.NativePassSceneEnabled)scene.AddVisible(frameVisible);
            }
            FrameProfiler.Lap(FrameProfiler.Section.Voxels);
            }
            if(drawScene)scene.CollectGuestSceneDepth(voxels);
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.RayScene))if(drawScene&&backend.WorldReady)scene.CollectFarSun(voxels,-(Vector3D)light.SunLightDirection);
            using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.RayScene)){if(!raysFirst)launch.RayFrame=drawScene?scene.BuildRayScene(voxels):null;scene.AttachFarSun(launch.RayFrame);}
            // Native uses a negative-height viewport for VRage's zero-to-one clip convention.
            // MyCamera supplies forward depth. Native main rendering uses reversed depth; shadow maps retain forward depth.
            MatrixD reversedProjection = viewProjection;
            reversedProjection.M13 = reversedProjection.M14 - reversedProjection.M13;
            reversedProjection.M23 = reversedProjection.M24 - reversedProjection.M23;
            reversedProjection.M33 = reversedProjection.M34 - reversedProjection.M33;
            reversedProjection.M43 = reversedProjection.M44 - reversedProjection.M43;
            if(drawScene && backend.WorldReady)
            {
                MatrixD projection=cameraProjection;projection.M13=projection.M14-projection.M13;projection.M23=projection.M24-projection.M23;projection.M33=projection.M34-projection.M33;projection.M43=projection.M44-projection.M43;
                var frameLight=light;
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.LightingSetup)){
                environment.Time=drawTime.Seconds; environment.GameplayFrame=frame.GameplayFrame; using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.EnvironmentDraw))environment.Draw(camera,cameraView*projection,light.SunLightDirection);
                using(StageAGuests(RendererCpuProfiler.Phase.GuestPreparationGate))using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GuestPreparation))BackendRuntime.RaisePreparation();
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.PostprocessConfigure))postprocess.Configure(backend,worldResolution.X,worldResolution.Y,renderConfiguration.User.AntialiasingMode==MyAntialiasingMode.FXAA,string.IsNullOrEmpty(postprocess.Settings.DirtTexture)?0:scene.TextureCache.GetTexture(postprocess.Settings.DirtTexture,false),cameraView,projection,renderConfiguration.User.AmbientOcclusionEnabled,frame.PostProcessingEnabled);
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.ProbesConfigure))probes.Configure(backend,camera,light,postprocess.Settings,scene.BackgroundOrientation,scene.TextureCache.GetTexture("Textures/Miscellaneous/ambient_brdf.dds",false),animationDelta,(float)drawTime.Seconds,()=>frame.ApplyBuildOrder?frame.ProbeAmbient:scene.GatherProbeAmbient(light.AmbientLightsGatherRadius,probes.Settings),renderSettings:renderConfiguration);
                frameLight.AmbientForwardPass+=probes.LastAmbient;
                FrameProfiler.Lap(FrameProfiler.Section.Setup);
                }
                // Resident topology binds uploaded shared allocation generations.
                // Finish every scene/lighting resource consumer before publishing it. Two build stages: stage B closes
                // the batch, and a (rare) topology publication flushes the open one itself; closing it here waited
                // out the previous frame's recording every frame.
                if(backend.GpuSceneEnabled&&!BuildStages){using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.EndUploads))backend.EndUploads();uploadsOpen=false;}
                backend.SetCensusPhase(2);
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Scene)){if(VulkanScene.OverlapPublicationEnabled)scene.FinishNativePassPublication();else scene.PublishNativePassScene();}if(scene.NativePassSceneEnabled||backend.GpuSceneEnabled)scene.AddVisible(frameVisible);
                JoinEffects();
                // Stage B's inputs (Plan 3 milestone 4): the world constants from stage A's state, and the projections.
                using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.FrameConstants))launch.WorldFrame=WorldConstants.Frame(backend.WorldFrameLayout,cameraView,projection,worldResolution.X,worldResolution.Y,frameLight,scene.BloomEmissiveness,scene.BackgroundOrientation,environment.Fog,(float)drawTime.Seconds,animationDelta,renderConfiguration,haveParticleCamera?(Vector3)(camera-previousParticleCamera):Vector3.Zero,postprocess.Settings,backend.ProbesAvailableForFrame,resolution.Fraction,frame.TextureMultipliers,into:launch.WorldFrame);
                NativeBackend.MatrixValues(reversedProjection,launch.Projection??=new float[16]);NativeBackend.MatrixValues(MatrixD.Invert(reversedProjection),launch.Inverse??=new float[16]);launch.WorldQueued=true;
                previousParticleCamera=camera;haveParticleCamera=true;
            }
            JoinEffects();
            MatrixD reversedFrame=viewProjection;reversedFrame.M13=reversedFrame.M14-reversedFrame.M13;reversedFrame.M23=reversedFrame.M24-reversedFrame.M23;reversedFrame.M33=reversedFrame.M34-reversedFrame.M33;reversedFrame.M43=reversedFrame.M44-reversedFrame.M43;
            launch.ViewProjection=reversedFrame;launch.Camera=camera;launch.DrawSeconds=drawTime.Seconds;launch.Light=light;launch.HqTarget=renderConfiguration.User.HqTarget;
            launch.TextureQuality=renderConfiguration.User.TextureQuality;
            launch.AtmosphereShaderQuality=renderConfiguration.User.AtmosphereShaderQuality;
            launch.VoxelShaderQuality=renderConfiguration.User.VoxelShaderQuality;
            launch.ShadowGPUQuality=renderConfiguration.User.ShadowGPUQuality;
            launch.SpriteCount=sprites.MainPacketsInto(ref launch.Sprites,backBuffer.X,backBuffer.Y);
            debugLines.Prepare(camera,launch.Lines);
            launch.ShadowUpdateMask=shadows.UpdateMask;launch.Emission=backend.CurrentEmission;backend.SealFrameEmission();
            previousDraw = drawTime;
            }
            catch { if(effectsJob!=null){effectsJob.Value.Join();effectsJob=null;} throw; }
        }
        catch{
            // A stage A that leaves early still delivers its captured calls, in order, and closes its uploads.
            try{if(drawScene)scene.EndBuild();}finally{try{SealCapture();if(launch.Captured){backend.ReplayBuildCapture();launch.Reported=true;backend.StageQueued();}}finally{EndOpenUploads();}}
            throw;
        }
        if(drawScene)scene.EndBuild();
        SealCapture();
        return launch;
    }
    // Plan 3 milestone 4: two launch records alternate between stage A (filling) and stage B (launching).
    readonly LaunchRecord[] launchRecords={new LaunchRecord(),new LaunchRecord()};int launchIndex;uint launchedShadowMask;
    LaunchRecord NextLaunch(){launchIndex^=1;var record=launchRecords[launchIndex];record.WorldQueued=false;record.Captured=false;record.Launched=record.Reported=false;record.SpriteCount=0;record.Emission=null;record.RayFrame=null;return record;}
    // Stage B ("launch"): the frame's tail, from stage A's record and emission only. It binds the emission, replays stage
    // A's captured frame inputs, queues the world, closes the upload batch, opens the frame slot and adds the sprites and
    // debug lines; SubmitFrame then raises the guest frame callback and launches the recording.
    void LaunchFrame(LaunchRecord launch)
    {
        if(!ProfileNativeStages){LaunchFrameCore(launch);return;}
        backend.AttachCriticalLaunch(launch.CriticalTicket);
        try {LaunchFrameCore(launch);}
        finally {backend.EndCriticalLaunch(launch.CriticalTicket);}
    }
    void LaunchFrameCore(LaunchRecord launch)
    {
        using var reflexOutput=backend.BindReflexOutput(launch.ReflexOutput);
        openReflexOutput=launch.ReflexOutput;
        using var bound=backend.BindEmission(launch.Emission);
        try{
            backend.SetCensusPhase(3);scene.RayFrame=launch.RayFrame;
            // Stage A's captured frame inputs reach native just before the world is queued.
            if(launch.Captured)backend.ReplayBuildCapture();
            reportingLaunch=launch;
            if(launch.WorldQueued){
                // A world past a device or memory bound (GpuSceneCapacityException: native result -2, or a managed arena past
                // the runtime's array bound) is refused before native publishes it. The frame then draws without its world
                // instead of failing; the next frame queues again. Docs/ResourceCaps.md.
                try{using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.QueueWorld))backend.QueueWorld(launch.WorldFrame,launch.Projection,launch.Inverse);}
                catch(GpuSceneCapacityException error){NoteWorldCapacityRefusal(error);backend.DiscardQueuedWorld();}
                FrameProfiler.Lap(FrameProfiler.Section.Queue);}
        }
        finally{
            reportingLaunch=null;ReportQueued(launch);
            // Two stages: the batch stage A opened (lazily, on its first upload) closes here.
            if(BuildStages){using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.EndUploads))backend.EndUploads();uploadsOpen=false;DebugSpin(DebugSpinB);}
            else EndOpenUploads();}
        backend.SetHdrQuality(launch.HqTarget);
        if(launch.WorldQueued)
        {
            backend.SetAtmosphereQuality(launch.AtmosphereShaderQuality);
            backend.SetVoxelShaderQuality(launch.VoxelShaderQuality);
            backend.SetShadowFilterQuality(launch.ShadowGPUQuality);
        }
        if(launch.WorldQueued&&launch.TextureQuality!=appliedModelTextureQuality)
        {
            backend.SetModelTextureQuality(launch.TextureQuality);
            appliedModelTextureQuality=launch.TextureQuality;
        }
        FrameProfiler.Lap(FrameProfiler.Section.Queue);
        var light=launch.Light;
        GuestBridge.SetFrameInputs(launch.Camera, light.SunColorRaw, light.SunLightDirection, light.SunDiffuseFactor, light.AmbientDiffuseFactor, launch.DrawSeconds);
        HoldGuestFrames();
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.FrameSlot))frameOpen = backend.BeginFrame(launch.ViewProjection, light.SunLightDirection, light.SunColorRaw * light.SunDiffuseFactor,
            new Vector3(0.06f * Math.Max(0.1f, light.AmbientDiffuseFactor)), new Color(3, 5, 12));
        FrameProfiler.Lap(FrameProfiler.Section.FrameSlot);
        launchedShadowMask=launch.ShadowUpdateMask;
        // Two stages: stage A(N+1) has fitted from this frame's cascades already, so they are redone instead of rolled back.
        if (!frameOpen) { ReleaseGuestFrames();if(BuildStages)shadows.RetryLaunchedFrame(launch.ShadowUpdateMask);else shadows.CancelPreparedFrame();FrameProfiler.Commit(Sandbox.MySandboxGame.IsPaused, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); return; }
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.Sprites))backend.DrawSprites(launch.Sprites,launch.SpriteCount);
        VulkanDebugLines.Draw(backend,launch.Lines);
        FrameProfiler.Lap(FrameProfiler.Section.Sprites);
    }
    // Plan 3 milestone 3: whether Build is capturing stage A's frame inputs (non-scene deferrable native calls and the
    // world-queue clear). Stage A seals them at its end; they replay where stage B starts (QueueWorld), and a stage A
    // that leaves early replays them itself.
    bool capturing;
    // World queues refused for capacity (see the QueueWorld call). Logged on the first refusal and every 600th after.
    public static int WorldCapacityRefusals { get; private set; }
    static void NoteWorldCapacityRefusal(GpuSceneCapacityException error){
        if(WorldCapacityRefusals++%600==0)VRage.Utils.MyLog.Default?.WriteLine($"SE-Vulkan: world frame past capacity, drawn without its world ({WorldCapacityRefusals} so far): {error.Message}");
    }
    MyTextureQuality appliedModelTextureQuality=MyTextureQuality.HIGH;
    void SealCapture(){if(!capturing)return;capturing=false;backend.SetBuildCapture(false);backend.SealBuildCapture();}
    // The probe plan inputs of the frame being built (the plan provider is created once and reads these).
    Vector3D buildCamera;MyEnvironmentLightData buildLight;MyTimeSpan buildDrawTime;float lastViewClip;
    public void Present()
    {
        // Split: the build thread submits the frame (SubmitFrame) unless Draw built it here.
        if (FrameSplit && !presentHere) return;
        presentHere = false;
        if (!frameOpen) { RendererCpuProfiler.EndFrame();FrameProfiler.Commit(Sandbox.MySandboxGame.IsPaused, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); return; }
        try { SubmitFrame(drawScene, true); }
        catch (Exception error) { Fatal(error); throw; }
    }
    // The frame's submission: guest frame callback, native recording, profiler commit. On the render thread (Present)
    // it also completes screenshots, closes the render thread's CPU-detail frame and samples diagnostics; the build
    // thread leaves those to Draw.
    NativeBackend.ReflexOutputToken openReflexOutput;
    void SubmitFrame(bool frameDrawScene, bool renderThread)
    {
        if (!frameOpen) { ReleaseGuestFrames();FrameProfiler.Commit(Sandbox.MySandboxGame.IsPaused, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); return; }
        using var reflexOutput=backend.BindReflexOutput(openReflexOutput);
        if (renderThread && captures.Count > 0) RequestCapture();
        FrameProfiler.Lap(FrameProfiler.Section.Host);
        long nativeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        GuestBridge.Bind(backend, scene);
        using (RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.GuestFrame))
        using (startupEvidence ? null : new ShaderStartupProgress("Guest effects"))
            BackendRuntime.RaiseFrame();
        if(renderThread&&backend.PipelinedRecordingEnabled)SampleDiagnostics();
        using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.NativeRecord)){if(backend.PipelinedRecordingEnabled)backend.EndFrameAsync();else backend.EndFrame();} frameOpen = false;ReleaseGuestFrames();backend.SetCensusPhase(0);
        shadows.CommitLaunchedFrame(launchedShadowMask);
        if(renderThread)RendererCpuProfiler.EndFrame();
        FrameProfiler.Since(FrameProfiler.Section.NativeRecord, nativeStart);
        var profiled = backend.GetWorkStats();
        var gpuProfile = backend.GetResolutionStats();
        FrameProfiler.Commit(Sandbox.MySandboxGame.IsPaused, profiled.SpotUs, profiled.ShadowUs, profiled.MainUs, profiled.ProbeUs, profiled.PrepareUs, profiled.TailUs, profiled.WaitUs, profiled.AcquireUs, profiled.ResetUs, profiled.WorldDraws,
            frameDrawScene && gpuProfile.TimingSupported != 0 ? gpuProfile.Samples : 0, gpuProfile.GpuMs);
        if(renderThread){CompleteCaptures();if(!backend.PipelinedRecordingEnabled)SampleDiagnostics();}
    }
    // Once a second. Its native reads are ordinary calls: with pipelined recording it runs before the
    // launch, because after it every read would wait for the whole recording.
    // Native counters for one diagnostics sample. Most getters are ordinary native calls, which wait out the recording
    // in flight: read inline from the split serial section once a second they stalled the frame 5-15 ms
    // (Docs/Performance-2026-12-22-ExplosionStall.md). With build stages, the build thread reads them where the launch
    // thread is idle (BuildStaged, between JoinLaunch and the next launch) and the render thread formats the result.
    sealed class DiagnosticSample
    {
        public NativeStats Stats;public NativeWorkStats Work;public NativePostprocessStats Post;public NativeTransparencyStats Transparency;public NativeParticleStats Particle;
        public NativeJobStats Jobs;public NativeProbeStats Probe;public NativeOcclusionStats Occlusion;public NativeHighlightStats Highlight;public NativeResolutionStats Resolution;
        public NativeSpotStats Spot;public NativeEnvironmentStats Environment;public NativeVoxelStats Voxel;
    }
    DiagnosticSample FetchDiagnostics()=>new DiagnosticSample{Stats=backend.GetStats(),Work=backend.GetWorkStats(),Post=backend.GetPostprocessStats(),Transparency=backend.GetTransparencyStats(),
        Particle=backend.GetParticleStats(),Jobs=backend.GetJobStats(),Probe=backend.GetProbeStats(),Occlusion=backend.GetOcclusionStats(),Highlight=backend.GetHighlightStats(),
        Resolution=backend.GetResolutionStats(),Spot=backend.GetSpotStats(),Environment=backend.GetEnvironmentStats(),Voxel=backend.GetVoxelStats()};
    volatile bool diagnosticsWanted;DiagnosticSample fetchedDiagnostics;DateTime diagnosticsWantedAt;
    // Build thread, launch idle: answer a pending request.
    void FetchWantedDiagnostics(){if(!diagnosticsWanted)return;diagnosticsWanted=false;Volatile.Write(ref fetchedDiagnostics,FetchDiagnostics());}
    private void SampleDiagnostics()
    {
        if ((DateTime.UtcNow - lastSample).TotalSeconds >= 1)
        {
            DiagnosticSample sample;
            if(FrameSplit&&BuildStages&&buildThread!=null){
                sample=Interlocked.Exchange(ref fetchedDiagnostics,null);
                // A build that never runs stage A (no world frame) cannot answer: read inline after 3 s.
                if(sample==null){if(!diagnosticsWanted){diagnosticsWanted=true;diagnosticsWantedAt=DateTime.UtcNow;return;}if((DateTime.UtcNow-diagnosticsWantedAt).TotalSeconds<3)return;diagnosticsWanted=false;sample=FetchDiagnostics();}
            }
            else sample=FetchDiagnostics();
            lastSample = DateTime.UtcNow;
            var stats = sample.Stats; VulkanDiagnostics.NativeFrame(stats, scene.ActorCount, scene.InstanceCount, scene.ModelCount, sprites.FontCount);
            var work=sample.Work;
            VulkanDiagnostics.Set("Upload scheduling",work.UploadBatches>0?SubsystemState.Active:SubsystemState.Ready,"Timeline batches="+work.UploadBatches+"; outstanding-slot waits="+work.UploadSlotWaits+"; two upload slots, 64 MiB staging cache per slot; main frame uniforms and instance streams use fenced frame slots.",stats.SubmittedFrames);
            if(work.WorldFrames>observedWork.WorldFrames)
            {
                VulkanDiagnostics.Set("Vanilla shader pass integration",SubsystemState.Active,"Stock material GBuffer, depth, directional/point/spot passes and HDR composition observed. Frames="+work.WorldFrames+"; material draws="+work.WorldDraws+"; instances="+work.WorldInstances+"; light passes="+work.LightingPasses+". Probe/BRDF, postprocessing and effect counters are reported below.",stats.SubmittedFrames);
                VulkanDiagnostics.Set("Actors and instancing",SubsystemState.Active,"Persistent stock geometry; instance count="+work.WorldInstances+" across "+work.WorldDraws+" material draws. Cube draws="+work.CubeDraws+".",stats.SubmittedFrames);
                if(work.SkinnedDraws>observedWork.SkinnedDraws)VulkanDiagnostics.Set("Character skinning",SubsystemState.Active,"Stock vertex shader consumed bone palettes; skinned draws="+work.SkinnedDraws+". Immutable vertices remain resident."+scene.CharacterStatus(),stats.SubmittedFrames);
                VulkanDiagnostics.Set("Sun and ambient lighting",SubsystemState.Active,"Stock deferred directional/ambient lighting consumed the GBuffer. Complete near/far GGX probes and the installed BRDF LUT feed diffuse/specular lighting after probe publication.",stats.SubmittedFrames);
                var post=sample.Post;VulkanDiagnostics.Set("Stock postprocessing",post.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Frames="+post.Frames+"; exposure="+post.ExposurePasses+"; histogram="+post.HistogramDispatches+"; bloom="+post.BloomPasses+"; tone="+post.ToneDispatches+"; FXAA="+post.FxaaPasses+"; SSAO="+post.SsaoPasses+"; chromatic/vignette="+post.ChromaticDispatches+"; HBAO="+post.HbaoPasses+"; stock CSM="+post.ShadowDispatches+".",stats.SubmittedFrames);
            }
            VulkanDiagnostics.Set("Presentation", SubsystemState.Active, "Native frame submissions/presentation observed.", stats.SubmittedFrames);
            VulkanDiagnostics.Set("Motion interpolation", interpolate && (interpolatedCameraFrames != 0 || scene.InterpolatedActorPoses != 0)
                ? SubsystemState.Active : SubsystemState.Ready,
                "Interpolated camera frames=" + interpolatedCameraFrames + "; rigid actor poses=" + scene.InterpolatedActorPoses + ".", stats.SubmittedFrames);
            bool meshEvidence = stats.MeshDraws > observedMeshDraws;
            if (stats.SpriteDraws > observedSpriteDraws) VulkanDiagnostics.Set("Sprites and clipping", SubsystemState.Active, "Sprite draw commands submitted; visual clipping acceptance pending.", stats.SubmittedFrames);
            if (sprites.FontCount > 0 && stats.SpriteDraws > observedSpriteDraws) VulkanDiagnostics.Set("Fonts", SubsystemState.Active, "Game glyph/kerning data loaded; HUD acceptance pending.", stats.SubmittedFrames);
            if (meshEvidence && scene.DrawnActors > observedActorDraws) VulkanDiagnostics.Set("Models and materials", SubsystemState.Active, "MWM/DDS stock material draws observed; advanced material parity pending.", stats.SubmittedFrames);
            if (meshEvidence && scene.SkinnedUploads > observedSkinUploads) VulkanDiagnostics.Set("Character skinning", SubsystemState.Active, "Copied bone transforms produced native vertex uploads; animation acceptance pending." + scene.CharacterStatus(), stats.SubmittedFrames);
            if (meshEvidence && scene.RenderDirectRotationUpdates > observedRotations) VulkanDiagnostics.Set("RenderDirect animations", SubsystemState.Active, "Source rotation animators updated scene transforms " + scene.RenderDirectRotationUpdates + " times; live animation review remains separate.", stats.SubmittedFrames);
            if (lcdPasses > observedLcdPasses) VulkanDiagnostics.Set("LCD targets", SubsystemState.Active, "Offscreen sprite passes=" + lcdPasses + "; source logical viewport and clipping applied; live LCD acceptance remains separate.", stats.SubmittedFrames);
            if (scene.SkyboxReady) VulkanDiagnostics.Set("Skybox", SubsystemState.Active, "DDS cubemap sampled by stock directional-light shader with source orientation.", stats.SubmittedFrames);
            if (scene.LightCount > 0) VulkanDiagnostics.Set("Local lighting", SubsystemState.Active, "Point/spot lights submitted; nearest 64 limit.", stats.SubmittedFrames);
            bool billboardEvidence = meshEvidence && scene.BillboardCount > observedBillboards;
            if (billboardEvidence) billboardEvidenceFrame = stats.SubmittedFrames;
            if (billboardEvidence || scene.UnsupportedBillboards > observedUnsupportedBillboards)
                VulkanDiagnostics.Set("Billboards", billboardEvidenceFrame != 0 ? SubsystemState.Active : SubsystemState.Ready, "Standard/additive packets submitted=" + scene.BillboardCount + "; unsupported or over-budget packets=" + scene.UnsupportedBillboards + ".", billboardEvidenceFrame);
            if (meshEvidence && scene.DrawnActors > observedActorDraws) VulkanDiagnostics.Set("Cascaded shadows", SubsystemState.Active, "Stock depth partners replay GPU instances/bones in up to eight quality-sized cascades; stock PCF, cascade blending and optional depth-aware Gaussian blur.", stats.SubmittedFrames);
            if (meshEvidence && scene.DitheredDraws > observedDitherDraws) VulkanDiagnostics.Set("Construction dithering", SubsystemState.Active, "Stock material dithering packets submitted=" + scene.DitheredDraws + ".", stats.SubmittedFrames);
            var transparent=sample.Transparency;var particle=sample.Particle;
            VulkanDiagnostics.Set("Glass, decals and OIT",transparent.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Stock glass draws="+transparent.GlassDraws+", instances="+transparent.Instances+", OIT resolves="+transparent.Resolves+", decal draws="+transparent.DecalDraws+", glass layer draws="+transparent.GlassLayerDraws+", copied decal residency="+decals.Count+". Stock near/far probe and BRDF inputs bound.",stats.SubmittedFrames);
            VulkanDiagnostics.Set("GPU particles",particle.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Stock CPU effects="+particles.Effects+", GPU frames="+particle.Frames+", compute dispatches="+particle.Dispatches+", indirect draws="+particle.Draws+", completed alive/dead="+particle.Alive+"/"+particle.Dead+", indices="+particle.Indices+". Counters read only from completed frame slots; no status stalls.",stats.SubmittedFrames);
            var jobs=sample.Jobs;ulong jobCount=0,jobWait=0;foreach(var kind in jobs.Kinds){jobCount+=kind.Jobs;jobWait+=kind.WaitNs;}
            VulkanDiagnostics.Set("Native job pool",jobCount>0?SubsystemState.Active:SubsystemState.Ready,"Workers="+jobs.Workers+" (SE_VULKAN_JOB_THREADS), stage threads="+jobs.StageThreads+"; jobs="+jobCount+", mean queue wait="+(jobCount>0?(jobWait/(double)jobCount/1000).ToString("0.0"):"0")+" us; managed render jobs on "+(RenderJobs.OnGameScheduler?"SE ParallelTasks (VeryHigh)":".NET thread pool")+"; voxel emit-ahead frames="+voxels.EmitAheadFrames+", fallbacks="+voxels.EmitAheadFallbacks+"; billboards ahead frames="+scene.BillboardAheadFrames+", fallbacks="+scene.BillboardAheadFallbacks+(scene.BillboardVerifyMatches+scene.BillboardVerifyMismatches>0?", verify matches="+scene.BillboardVerifyMatches+", mismatches="+scene.BillboardVerifyMismatches:"")+".",stats.SubmittedFrames);
            if(scene.EarlyPassPrepareEnabled)VulkanDiagnostics.Set("Early pass preparation",scene.EarlyPrepareHits>0?SubsystemState.Active:SubsystemState.Ready,"Kept="+scene.EarlyPrepareHits+"; re-prepared="+scene.EarlyPrepareMisses+(VulkanScene.OverlapPublicationEnabled?"; overlapped publication, republished="+scene.PublicationRepublishes+", "+scene.PublicationTiming():"")+".",stats.SubmittedFrames);
            if(VulkanScene.FramePacketVerifyEnabled)VulkanDiagnostics.Set("Frame packet verify",scene.FramePacketMismatches==0?SubsystemState.Active:SubsystemState.Failed,"Actor frame checks="+scene.FramePacketChecks+"; mismatches="+scene.FramePacketMismatches+(scene.FramePacketFirstMismatch!=null?"; first: "+scene.FramePacketFirstMismatch:"")+".",stats.SubmittedFrames);
            VulkanDiagnostics.Set("Flares",scene.FlareQueries>0?SubsystemState.Active:SubsystemState.Ready,"GPU depth queries="+scene.FlareQueries+", additive flare billboards="+scene.FlareBillboards+"; stock intensity curves and types; 16-sample asynchronous occlusion, up to two-frame latency.",stats.SubmittedFrames);
            var probeStats=sample.Probe;VulkanDiagnostics.Set("Environment probes",probeStats.Ready!=0?SubsystemState.Active:SubsystemState.Ready,"Faces="+probeStats.Faces+"; geometry="+probeStats.GeometryDraws+"; GGX="+probeStats.PrefilterPasses+"; blend="+probeStats.BlendPasses+"; atmosphere="+probeStats.AtmospherePasses+"; published="+probeStats.Ready,stats.SubmittedFrames);
            var visibility=sample.Occlusion;var ambient=sample.Post;VulkanDiagnostics.Set("Fixed exposure tone mapping",ambient.ToneDispatches>0?SubsystemState.Active:SubsystemState.Ready,"Stock tone dispatches="+ambient.ToneDispatches+"; fixed or histogram exposure selected by copied postprocess settings.",stats.SubmittedFrames);VulkanDiagnostics.Set("Occlusion and SSAO/HBAO",visibility.Queries>0 || ambient.HbaoPasses>0 || ambient.SsaoPasses>0?SubsystemState.Active:SubsystemState.Ready,"Queries="+visibility.Queries+"; completed="+visibility.Results+"; hidden="+visibility.Occluded+"; scene culls="+scene.OcclusionCulls+"; SSAO="+ambient.SsaoPasses+"; HBAO="+ambient.HbaoPasses,stats.SubmittedFrames);
            var highlight=sample.Highlight;VulkanDiagnostics.Set("Exposure, bloom and highlights",ambient.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Exposure="+ambient.ExposurePasses+"; bloom="+ambient.BloomPasses+"; highlight geometry="+highlight.Draws+"; blur="+highlight.BlurPasses+"; composition="+highlight.Compositions,stats.SubmittedFrames);
            var dynamicResolution=sample.Resolution;VulkanDiagnostics.Set("Postprocessing and upscale",ambient.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Stock tone/FXAA/chromatic pipeline; world="+dynamicResolution.Width+"x"+dynamicResolution.Height+"; output="+dynamicResolution.OutputWidth+"x"+dynamicResolution.OutputHeight+"; fraction="+dynamicResolution.Fraction+"; completed GPU ms="+dynamicResolution.GpuMs+"; timestamp samples="+dynamicResolution.Samples+"; stock DRS heuristic and bilinear upscale.",stats.SubmittedFrames);
            var spotStats=sample.Spot;VulkanDiagnostics.Set("Spotlight shadows",spotStats.Draws>0?SubsystemState.Active:SubsystemState.Ready,"Depth draws="+spotStats.Draws+"; quality map creations="+spotStats.Maps+"; cookie passes="+spotStats.Cookies+"; bounded to 16 nearest shadowed spots.",stats.SubmittedFrames);
            var environmentStats=sample.Environment;
            VulkanDiagnostics.Set("Planet atmosphere/clouds",environmentStats.Frames>0?SubsystemState.Active:SubsystemState.Ready,"Atmospheres="+environment.AtmosphereCount+", clouds="+environment.CloudCount+", atmosphere draws="+environmentStats.AtmosphereDraws+", cloud draws="+environmentStats.CloudDraws+", LUT dispatches="+environmentStats.LutDispatches+", resident LUTs="+environmentStats.Luts,stats.SubmittedFrames);
            VulkanDiagnostics.Set("Weather fog",environment.FogUpdates>0?SubsystemState.Active:SubsystemState.Ready,"Stock world, sky and atmosphere fog constants; updates="+environment.FogUpdates+". Stock precipitation uses the GPU particle bridge.",stats.SubmittedFrames);
            VulkanDiagnostics.Set("Voxel foliage/wind",environmentStats.FoliageDraws>0?SubsystemState.Active:SubsystemState.Ready,"Stock grass/pebble GS; persistent points generated="+voxels.Foliage.GeneratedPoints+", draws="+environmentStats.FoliageDraws+", submitted points="+environmentStats.FoliagePoints,stats.SubmittedFrames);
            var voxelStats=sample.Voxel;
            VulkanDiagnostics.Set("Planets and atmosphere",voxels.PlanetCount>0 && voxelStats.Frames>0 && environmentStats.AtmosphereDraws>0?SubsystemState.Active:SubsystemState.Ready,"Planet clipmaps="+voxels.PlanetCount+"; stock spherization, infinite reverse depth, far-frustum culling and main-view scattering. Atmosphere probe capture and stock exposure are integrated; cross-backend image parity remains under review.",stats.SubmittedFrames);
            VulkanDiagnostics.Set("Clouds, fog, foliage and weather",environmentStats.CloudDraws>0 && environmentStats.FoliageDraws>0?SubsystemState.Active:SubsystemState.Ready,"Stock shells, world/sky/atmosphere fog, grass/pebbles and wind integrated; stock precipitation uses GPU particles.",stats.SubmittedFrames);
            VulkanDiagnostics.Set("Voxels",voxelStats.Frames>0?SubsystemState.Active:SubsystemState.Ready,
                "Stock triplanar/depth; actors="+voxels.ActorCount+", cells="+voxels.CellCount+", visible="+voxels.VisibleCells+", LOD="+voxels.LodStatus+", mesh updates="+voxels.MeshUpdates+", frames="+voxelStats.Frames+", draws="+voxelStats.Draws+", meshes="+voxelStats.Meshes+", arrays="+voxelStats.Arrays+", material groups="+voxelStats.Materials+", resident bytes="+voxels.Materials.ResidentBytes+"; requested atlas tier="+voxels.Materials.RequestedSize+"px, resident pages="+voxels.Materials.AtlasStatus+" (512 MiB budget); source DDS separate. Atomic LOD swaps; planet spherization supplied; timed fades pending.",stats.SubmittedFrames);
            observedWork=work;
            observedMeshDraws = stats.MeshDraws; observedSpriteDraws = stats.SpriteDraws;
            observedSkinUploads = scene.SkinnedUploads; observedRotations = scene.RenderDirectRotationUpdates;
            observedLcdPasses = lcdPasses; observedDitherDraws = scene.DitheredDraws; observedActorDraws = scene.DrawnActors;
            observedBillboards = scene.BillboardCount; observedUnsupportedBillboards = scene.UnsupportedBillboards;
            // A healthy menu-only session may exit without world meshes. Creative acceptance is tracked independently.
            if (!startupEvidence && stats.PresentedFrames >= 120 && stats.SpriteDraws > 0 && sprites.FontCount > 0 && stats.ValidationErrors == 0)
            {
                startupEvidence = true; BackendRuntime.MarkStartupSuccessful();
                VulkanDiagnostics.Set("Bootstrap", SubsystemState.Active, "Factory/device startup healthy; presented UI evidence observed. Creative acceptance is tracked separately.", stats.SubmittedFrames);
            }
        }
    }
    private void Fatal(Exception error) { frameOpen = false; sessionLog?.Fail("Exception in render! Vulkan native failure: " + error.Message, error); BackendRuntime.FailStartup("Vulkan active-session failure: " + error.Message); VulkanDiagnostics.Set("Presentation", SubsystemState.Failed, error.Message); }
    private void ProcessMessages(bool draw)
    {
        FrameProcessStatus = FrameProcessStatusEnum.NoProcess;
        while (true)
        {
            var frame = SharedData.GetRenderFrame(out bool preFrame);
            if (frame == null) { FrameProcessStatus = FrameProcessStatusEnum.NoFrame; break; }
            messageTime = frame.UpdateTimestamp.Seconds;
            if (!frame.Processed && messageTime > 0 && messageTime != lastUpdateTime)
            {
                lastUpdateTime = messageTime;
                updateArrival = CurrentDrawTime.Seconds;
            }
            scene.MotionMessageTime = interpolate ? messageTime : 0;
            if (preFrame) { if (!frame.Processed) FrameProcessStatus = FrameProcessStatusEnum.Skipped; ProcessPreFrame(frame, true); continue; }
            FrameProcessStatus = frame.Processed ? FrameProcessStatusEnum.AlreadyProcessed : FrameProcessStatusEnum.Success;
            ProcessFrame(frame, draw); break;
        }
        scene.MotionMessageTime = messageTime = 0;
        ProcessFrame(SharedData.MessagesForNextFrame, draw); ProcessPreFrame(SharedData.MessagesForNextFrame, false);
    }
    private void SetCameraView(MatrixD view, Vector3D position)
    {
        cameraWorld = MatrixD.Invert(view);
        if (scene != null) scene.CameraWorld = cameraWorld;
        camera = position;
        voxelFrustum = voxelFrusta.Next(view * cameraCullProjection);
        voxelDrawFrustum = voxelDrawFrusta.Next(view * cameraFarProjection);
        cameraView = view;
        cameraView.Translation = Vector3D.Zero;
        viewProjection = cameraView * cameraProjection;
    }

    private void ProcessFrame(MyUpdateFrame frame, bool draw)
        => RenderFrameProtocol.Process(frame, draw, dispatchMessage);
    private void ProcessPreFrame(MyUpdateFrame frame, bool returnShared)
        => RenderFrameProtocol.Retire(frame, dispatchMessage, returnShared ? returnPreFrame : null);
    private void ProcessProfiled(MyRenderMessageBase message)
    {
        if (!RendererCpuProfiler.BeginMessage()) { Process(message); return; }
        try { Process(message); } finally { RendererCpuProfiler.EndMessage((int)message.MessageType); }
    }
    private void Process(MyRenderMessageBase message)
    {
        annotation = (int)message.MessageType;
        bool cameraContinuous = false;
        if (message.MessageType == MyRenderMessageEnum.SetCameraViewMatrix &&
            !cameraGuard.Accept((MyRenderMessageSetCameraViewMatrix)message, out cameraContinuous))
        {
            if (!cameraRefusalLogged) { cameraRefusalLogged = true; sessionLog?.Write("The game sent a camera that is not a number; the last valid camera stays in use. Further cases are not logged."); }
            VulkanDiagnostics.Message(message.MessageType, MessageDisposition.Handler);
            return;
        }
        // Split: these touch Build state directly (clears, device and render settings), or replace and unload native
        // textures (generated textures, texture unloads) that Build's frame and its upload batch may use; every
        // handler sees them joined. All are rare (load, unload, settings), so the join costs no steady-state overlap.
        if (buildThread != null && message.MessageType switch
            {
                MyRenderMessageEnum.UnloadData or MyRenderMessageEnum.SwitchRenderSettings or MyRenderMessageEnum.SwitchDeviceSettings
                    or MyRenderMessageEnum.CreateGeneratedTexture or MyRenderMessageEnum.ResetGeneratedTexture or MyRenderMessageEnum.DestroyGeneratedTexture
                    or MyRenderMessageEnum.UpdateGeneratedTexture
                    or MyRenderMessageEnum.UnloadTexture or MyRenderMessageEnum.UnloadTextures => true,
                _ => false
            }) JoinBuild();
        probes.Process(message);shadows.Process(message);if(message.MessageType==MyRenderMessageEnum.UnloadData)postprocess.Process(message);
        decals?.Observe(message);if(decals!=null&&decals.Process(message)){VulkanDiagnostics.Message(message.MessageType,MessageDisposition.Handler);return;}
        if(particles!=null && particles.Process(message)){VulkanDiagnostics.Message(message.MessageType,MessageDisposition.Handler);return;}
        if(environment!=null && environment.Process(message)){if(message is MyRenderMessageRemoveRenderObject er)MyRenderProxy.RemoveMessageId(er.ID,MyRenderProxy.GetObjectType(er.ID));VulkanDiagnostics.Message(message.MessageType,MessageDisposition.Handler);return;}
        if(voxels!=null && voxels.Process(message)){if(message is MyRenderMessageRemoveRenderObject vr){var type=MyRenderProxy.GetObjectType(vr.ID);if(type!=MyRenderProxy.ObjectType.Invalid)MyRenderProxy.RemoveMessageId(vr.ID,type);}VulkanDiagnostics.Message(message.MessageType,MessageDisposition.Handler);return;}
        if (media != null && media.Process(message)) { VulkanDiagnostics.Message(message.MessageType, MessageDisposition.Handler); return; }
        if (sprites.Process(message)) { VulkanDiagnostics.Message(message.MessageType, MessageDisposition.Handler); return; }
        if (scene.Process(message))
        {
            if (message is MyRenderMessageRemoveRenderObject remove) MyRenderProxy.RemoveMessageId(remove.ID, MyRenderProxy.GetObjectType(remove.ID));
            if (message.MessageType != MyRenderMessageEnum.SetCameraViewMatrix && message.MessageType != MyRenderMessageEnum.UpdateRenderEnvironment)
            { VulkanDiagnostics.Message(message.MessageType, MessageDisposition.Handler); return; }
        }
        MessageDisposition disposition = MessageDisposition.Handler;
        if(postprocess.Process(message)){VulkanDiagnostics.Message(message.MessageType,MessageDisposition.Handler);return;}
        switch (message.MessageType)
        {
            case MyRenderMessageEnum.DrawCommands:
                foreach (var child in ((MyRenderMessageDrawCommands)message).Messages) dispatchMessage(child); break;
            case MyRenderMessageEnum.DrawScene: drawScene = true; break;
            case MyRenderMessageEnum.SetCameraViewMatrix:
                var cam = (MyRenderMessageSetCameraViewMatrix)message;
                haveCamera = true; voxelFar = cam.FarPlane; cameraSmooth = cameraContinuous;
                cameraCullProjection = cam.ProjectionMatrix; cameraFarProjection = cam.ProjectionFarMatrix;
                cameraProjection=cam.FOV>0?ReverseDepth(Matrix.CreatePerspectiveFovRhInfiniteComplementary(cam.FOV,BackBufferResolution.X/(float)BackBufferResolution.Y,cam.NearPlane)):cam.ProjectionMatrix;cameraProjection.M31=cam.ProjectionOffsetX;cameraProjection.M32=cam.ProjectionOffsetY;
                latestCameraView = cam.ViewMatrix;
                latestCameraPosition = cam.CameraPosition;
                SetCameraView(latestCameraView, latestCameraPosition);
                if (interpolate)
                {
                    var pose = cameraWorld;
                    pose.Translation = latestCameraPosition;
                    cameraHistory.Push(pose, messageTime, cameraContinuous);
                }
                cameraBlended = false;
                break;
            case MyRenderMessageEnum.UpdateShadowSettings:
                if(!shadows.StockFittingEnabled || !shadows.StockSchedulingEnabled){disposition=MessageDisposition.Pending;Pending(message,"Simplified shadow fallback selected; enable stock fitting and scheduling for projected-size pruning and usage-based cascade cadence.");}
                break;
            case MyRenderMessageEnum.UpdatePlanetSettings:break;
            case MyRenderMessageEnum.UpdateNewLoddingSettings:disposition=MessageDisposition.Pending;Pending(message,"Model LOD selection and atmosphere/cloud fade duration applied; full per-pass LOD parity remains pending.");break;
            case MyRenderMessageEnum.UpdateRenderEnvironment:
                light = ((MyRenderMessageUpdateRenderEnvironment)message).Data.EnvironmentLight; textureMultipliers=((MyRenderMessageUpdateRenderEnvironment)message).Data.TextureMultipliers; break;
            case MyRenderMessageEnum.VideoAdaptersRequest:
                var response = MyRenderProxy.MessagePool.Get<MyRenderMessageVideoAdaptersResponse>(MyRenderMessageEnum.VideoAdaptersResponse);
                response.Adapters = adapters; EnqueueOutputMessage(response); break;
            case MyRenderMessageEnum.SwitchRenderSettings:renderConfiguration=((MyRenderMessageSwitchRenderSettings)message).Settings;if(scene!=null)scene.OldResources.GeometryArrays=renderConfiguration.UseGeometryArrayTextures;sessionLog?.RenderSettings(renderConfiguration);backend?.SetTextureAnisotropy(AnisotropySamples(renderConfiguration.User.AnisotropicFiltering));disposition=MessageDisposition.Pending;Pending(message,"Stock Graphics menu render settings applied, including voxel, atmosphere and cascade shader quality. Additional debug settings have partial coverage.");break;
            case MyRenderMessageEnum.SwitchDeviceSettings: SwitchDeviceSettings(((MyRenderMessageSwitchDeviceSettings)message).Settings); break;
            case MyRenderMessageEnum.CreateGeneratedTexture:
                var create = (MyRenderMessageCreateGeneratedTexture)message;
                var pixels = ConvertPixels(create.Width, create.Height, create.Data, create.Type == MyGeneratedTextureType.Alphamask);
                var target = new Generated { Width = create.Width, Height = create.Height, Pixels = pixels, MipMaps=create.GenerateMipMaps, Mask = create.Type == MyGeneratedTextureType.Alphamask };
                target.Handle = scene.TextureCache.PutGenerated(create.TextureName, target.Width, target.Height, pixels); generated[create.TextureName] = target; break;
            case MyRenderMessageEnum.ResetGeneratedTexture:
                var reset = (MyRenderMessageResetGeneratedTexture)message;
                if (generated.TryGetValue(reset.TextureName, out var existing)) { existing.Pixels = ConvertPixels(existing.Width, existing.Height, reset.Data, reset.Data != null && reset.Data.Length == existing.Width * existing.Height); existing.Handle = scene.TextureCache.PutGenerated(reset.TextureName, existing.Width, existing.Height, existing.Pixels); } break;
            case MyRenderMessageEnum.DestroyGeneratedTexture:
                var destroy = (MyRenderMessageDestroyGeneratedTexture)message; generated.Remove(destroy.TextureName); scene.TextureCache.RemoveGenerated(destroy.TextureName); break;
            case MyRenderMessageEnum.UpdateGeneratedTexture:
                // SE 1.211 MyFileTextureManager.UpdateGeneratedTexture: rewrite mip 0 of a live generated texture (4 bytes per
                // RGBA pixel, 1 per alpha-mask pixel) and regenerate its mips. Missing or short data is ignored; longer data
                // contributes its leading bytes, as stock UpdateMip0 reads only width * height texels.
                var updateGenerated = (MyRenderMessageUpdateGeneratedTexture)message;
                if (updateGenerated.Data != null && generated.TryGetValue(updateGenerated.TextureName, out var liveGenerated))
                {
                    int generatedCount = checked(liveGenerated.Width * liveGenerated.Height * (liveGenerated.Mask ? 1 : 4));
                    if (updateGenerated.Data.Length >= generatedCount)
                    {
                        byte[] generatedBytes = updateGenerated.Data;
                        if (generatedBytes.Length != generatedCount) { generatedBytes = new byte[generatedCount]; Buffer.BlockCopy(updateGenerated.Data, 0, generatedBytes, 0, generatedCount); }
                        liveGenerated.Pixels = ConvertPixels(liveGenerated.Width, liveGenerated.Height, generatedBytes, liveGenerated.Mask);
                        liveGenerated.Handle = scene.TextureCache.PutGenerated(updateGenerated.TextureName, liveGenerated.Width, liveGenerated.Height, liveGenerated.Pixels);
                    }
                }
                break;
            case MyRenderMessageEnum.RenderOffscreenTexture:
                var offscreen = (MyRenderMessageRenderOffscreenTexture)message;
                if (generated.TryGetValue(offscreen.OffscreenTexture, out var surface))
                {
                    NativeSprite[] targetSprites;using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.OffscreenTargets))targetSprites=sprites.ConsumeTarget(offscreen.OffscreenTexture);
                    using(RendererCpuProfiler.Measure(RendererCpuProfiler.Phase.OffscreenNative))backend.RenderTexture(surface.Handle, surface.Width, surface.Height, offscreen.BackgroundColor ?? Color.Transparent, targetSprites, offscreen.AspectRatio,surface.MipMaps); lcdPasses++;
                }
                else Pending(message, "Generated LCD target was not created: " + offscreen.OffscreenTexture); break;
            case MyRenderMessageEnum.TakeScreenshot:
                var capture = (MyRenderMessageTakeScreenshot)message;
                captures.Enqueue(new Capture { Path = capture.PathToSave, Notify = capture.ShowNotification, IgnoreSprites = capture.IgnoreSprites, Scale = capture.SizeMultiplier }); break;
            case MyRenderMessageEnum.UnloadTextures:
                foreach (string file in ((MyRenderMessageUnloadTextures)message).Files) scene.TextureCache.Unload(file); break;
            case MyRenderMessageEnum.UnloadData:
                lastViewClip=0;sessionLog?.UnloadSession();textureMultipliers=MyTextureDebugMultipliers.Defaults;
                decals?.Clear();particleCameraReset=true;haveCamera=false;cameraGuard=default;cameraBlended=false;cameraHistory=default;lastUpdateTime=0;particles?.Clear();environment?.Clear(); voxels?.BindOwnerThread(); voxels?.Clear(); scene.Clear(); sprites.Clear(); generated.Clear(); break;
            case MyRenderMessageEnum.DebugDrawLine3D: debugLines.Add((MyRenderMessageDebugDrawLine3D)message); break;
            case MyRenderMessageEnum.DebugClearPersistentMessages: debugLines.ClearPersistent(); break;
            case MyRenderMessageEnum.SetFrameTimeStep: animationClock.StepOverride = ((MyRenderMessageSetFrameTimeStep)message).TimeStepInSeconds; break;
            case MyRenderMessageEnum.CollectGarbage: GC.Collect(); break;
            case MyRenderMessageEnum.UpdateGameplayFrame: gameplayFrame = ((MyRenderMessageUpdateGameplayFrame)message).GameplayFrame; break;
            case MyRenderMessageEnum.ScreenshotTaken:
            case MyRenderMessageEnum.ExportToObjComplete:
            case MyRenderMessageEnum.Error:
            case MyRenderMessageEnum.VideoAdaptersResponse:
            case MyRenderMessageEnum.CreatedDeviceSettings:
            case MyRenderMessageEnum.MainThreadCallback:
            case MyRenderMessageEnum.TasksFinished:
            case MyRenderMessageEnum.ParticleEffectRemoved: disposition = MessageDisposition.OutboundResponse; break;
            case MyRenderMessageEnum.InvalidateClipmapRange:
            case MyRenderMessageEnum.ClipmapsReady:
            case MyRenderMessageEnum.RebuildCullingStructure:
            case MyRenderMessageEnum.CreateEffect:
            case MyRenderMessageEnum.UpdateNewPipelineSettings:
            case MyRenderMessageEnum.UpdateMaterialsSettings:
            case MyRenderMessageEnum.UpdateEnvironmentMap:
            case MyRenderMessageEnum.SetDecalsBlacklist:
            case MyRenderMessageEnum.Dx12FeatureMenu:
            case MyRenderMessageEnum.SetCullObjectBody:
            case MyRenderMessageEnum.DebugDrawLine3DBatch: disposition = MessageDisposition.BaselineNoOp; break;
            default: disposition = MessageDisposition.Pending; Pending(message, message.MessageType == MyRenderMessageEnum.UpdatePostprocessSettings
                ? "Material BloomEmissiveness applied; exposure, bloom and remaining postprocess settings are pending."
                : "No Vulkan handler; follow the visual parity registry."); break;
        }
        VulkanDiagnostics.Message(message.MessageType, disposition);
    }
    private static MatrixD ReverseDepth(MatrixD matrix){matrix.M13=matrix.M14-matrix.M13;matrix.M23=matrix.M24-matrix.M23;matrix.M33=matrix.M34-matrix.M33;matrix.M43=matrix.M44-matrix.M43;return matrix;}
    private void Pending(MyRenderMessageBase message, string reason)
    { if (pendingWarnings.Add(message.MessageType)) VulkanDiagnostics.Failure(message.MessageType + ": " + reason); }
    private static byte[] ConvertPixels(int width, int height, byte[] bytes, bool mask)
    {
        var result = new byte[checked(width * height * 4)];
        if (bytes == null) return result;
        if (!mask) { if (bytes.Length != result.Length) throw new InvalidDataException("Generated RGBA byte count mismatch."); Buffer.BlockCopy(bytes, 0, result, 0, result.Length); }
        else { if (bytes.Length != width * height) throw new InvalidDataException("Generated alpha byte count mismatch."); for (int i = 0; i < bytes.Length; i++) { result[i * 4] = result[i * 4 + 1] = result[i * 4 + 2] = 255; result[i * 4 + 3] = bytes[i]; } }
        return result;
    }
    private void PublishScreenSize(int width, int height)
    {
        try
        {
            var sandbox = Type.GetType("Sandbox.MySandboxGame, Sandbox.Game", true);
            var update = sandbox.GetMethod("UpdateScreenSize", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int), typeof(int), typeof(MyViewport) }, null)
                ?? throw new MissingMethodException(sandbox.FullName, "UpdateScreenSize");
            var singleton = sandbox.GetField("Static", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingFieldException(sandbox.FullName, "Static");
            var game = singleton.GetValue(null) ?? throw new InvalidOperationException("Game singleton is not initialized.");
            var invoke = sandbox.GetMethod("Invoke", new[] { typeof(Action), typeof(string), typeof(int), typeof(int) })
                ?? throw new MissingMethodException(sandbox.FullName, "Invoke");
            var viewport = MainViewport;
            invoke.Invoke(game, new object[] { (Action)(() =>
            {
                update.Invoke(null, new object[] { width, height, viewport });
                sessionLog?.Write("Game screen size published: " + width + "x" + height);
            }), "Vulkan resolution", -1, 0 });
        }
        catch (Exception error) { sessionLog?.Write("Screen size publish failed: " + error.GetBaseException().Message); }
    }
    private void EngageExclusiveFullscreen(MyRenderDeviceSettings value, uint width, uint height, int vsync)
    {
        bool fullscreen = host != null && !host.IsLinux && value.WindowMode == MyWindowModeEnum.Fullscreen;
        bool exclusive = fullscreen && ExclusiveFullscreenChoice.Enabled;
        if (fullscreen && !exclusive) host.EnsureDisplayMode(value);
        if (exclusive) host.RestoreDisplayMode();
        backend.SetExclusiveFullscreen(exclusive ? host.OutputMonitor : IntPtr.Zero);
        // The swapchain follows the live client while the selected mode remains
        // the logical world/HUD resolution scaled across that output.
        backend.ResizeOutput(width, height, (uint)value.BackBufferWidth, (uint)value.BackBufferHeight, vsync);
        if (!fullscreen) return;
        if (!exclusive)
        {
            sessionLog?.Write(string.IsNullOrEmpty(host.LastDisplayChange) ? "Fullscreen presentation" : "Fullscreen presentation; " + host.LastDisplayChange);
            return;
        }
        if (!backend.RefreshExclusiveFullscreen() && host.EnsureDisplayMode(value))
        {
            // The mode switch resized the output under the swapchain built above. Rebuild it at the new
            // client size, which also retries acquisition now that the window covers the selected mode.
            var output = DisplayPlacement.PresentationSize((int)host.Width, (int)host.Height, value.BackBufferWidth, value.BackBufferHeight);
            backend.ResizeOutput((uint)output.Width, (uint)output.Height, (uint)value.BackBufferWidth, (uint)value.BackBufferHeight, vsync);
            backend.RefreshExclusiveFullscreen();
        }
        sessionLog?.Write((backend.ExclusiveFullscreen ? "Exclusive fullscreen acquired" : "Exclusive fullscreen unavailable; display mode fallback") + (string.IsNullOrEmpty(host.LastDisplayChange) ? "" : "; " + host.LastDisplayChange));
        exclusiveWatchUntil = System.Diagnostics.Stopwatch.GetTimestamp() + 10 * System.Diagnostics.Stopwatch.Frequency;
        exclusiveWatchNext = 0; exclusiveWatchState = backend.ExclusiveFullscreen;
    }
    // For ten seconds after a switch, log once a second whether exclusive mode is still held. The native
    // side releases a lost mode and falls back to windowed presentation; this records when that happened.
    private long exclusiveWatchUntil, exclusiveWatchNext; private bool exclusiveWatchState;
    private void WatchExclusiveFullscreen()
    {
        if (exclusiveWatchUntil == 0) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now < exclusiveWatchNext) return;
        if (now > exclusiveWatchUntil) { exclusiveWatchUntil = 0; return; }
        exclusiveWatchNext = now + System.Diagnostics.Stopwatch.Frequency;
        bool held = backend.RefreshExclusiveFullscreen();
        if (held == exclusiveWatchState) return;
        exclusiveWatchState = held;
        var presented = backend.GetStats();
        sessionLog?.Write((held ? "Exclusive fullscreen regained" : "Exclusive fullscreen lost; presenting windowed") + "; swapchain " + presented.Width + "x" + presented.Height + ", window client " + host.Width + "x" + host.Height);
    }
    public MyTimeSpan GetDrawCpuNOPGap() => MyTimeSpan.Zero;
    public void UpdateDRSScale() { }
    public void UpdateScreenDeviceState()
    {
        // The selected resolution stays in effect. A moved or unfocused window must not
        // replace it with the client rectangle; the swapchain is recreated when it is out of date.
    }
    public void Ansel_DrawScene() => VulkanDiagnostics.Set("Advanced capture", SubsystemState.Unavailable, "Ansel requires a Vulkan-specific integration.");
    public bool IsVideoValid(uint id) => media?.IsValid(id) == true;
    public VideoState GetVideoState(uint id) => media?.State(id) ?? VideoState.Stopped;
    public void GenerateShaderCache(bool clean, bool fastBuild, OnShaderCacheProgressDelegate progress) => VulkanDiagnostics.Set("Shaders", SubsystemState.Ready, "Installed stock HLSL catalog is authenticated SPIR-V; runtime integration and reload acceptance are tracked separately.");
    public string GetLastExecutedAnnotation() { int last = annotation; return last < 0 ? "Bootstrap" : ((MyRenderMessageEnum)last).ToString(); }
    public string GetStatistics() => VulkanDiagnostics.Report();
    public void SetTimings(MyTimeSpan cpuDraw, MyTimeSpan cpuWait) { }
    public Vector2 GetTextureSize(string name) => scene != null && scene.TextureCache.GetSize(name, out int width, out int height) ? new Vector2(width, height) : Vector2.Zero;
    public bool IsTextureLoaded(string name) => scene != null && scene.TextureCache.IsLoaded(name);
    public float GetDRSDebugData() => resolution.Fraction;
}
