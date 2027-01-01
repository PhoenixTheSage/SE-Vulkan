# Anomaly guest activation and stock shader inputs

The 2026-10-16 repair spans Anomaly's guest compiler/submission path and `Native/src/guest.inc`.

The native bridge accepts b0 layouts up to 256 bytes for owned programs, or the exact 1280-byte stock Frame.hlsli used by the world renderer. Stock frame bytes are copied intact; owned camera render-size fields must never overwrite stock matrix bytes. Typed pack storage buffers are accepted at t7–t13, alongside celestial t1. When no catalog override is present, t10/t11 borrow the current world slot's point-light/tile buffers, including the GPU tile variant. The world retains ownership and retirement. Existing producer barriers and read-only fragment access match the stock deferred-lighting consumer.

Replacing a guest image waits for device users of the old allocation. Anomaly reuses image ids across resizing rather than accumulating abandoned images.

Anomaly now waits for the bound native frame callback before compiling and allocating. It supplies stock/pack include roots and slot defines, retains failures, honors manifest binds/priority, and publishes owned products before consumers. Driver-facing bytes pass through SE-Vulkan's existing `SpirvRuntimeModule.Prepare`. The cached artifact retains reflection annotations; see the Khronos [HLSL functionality](https://github.khronos.org/SPIRV-Registry/extensions/GOOGLE/SPV_GOOGLE_hlsl_functionality1.html) and [user type](https://github.khronos.org/SPIRV-Registry/extensions/GOOGLE/SPV_GOOGLE_user_type.html) extension contracts.

Regression commands from the sibling Anomaly repository:

```powershell
dotnet run --project Tests/GuestRuntime -c Release -- . --packs --gpu
```

On 2026-10-16, an RTX 5070 Ti accepted all 30 tested pipelines and passed the stock-frame/UV pixel fixture. Native ABI/GPU smoke and SE-Vulkan GuestDraw passed. The machine did not have Vulkan validation layers available. Packet/catalog checks use Anomaly's production submission code with a recording bridge and are not evidence that every pack drew in a loaded world. Live DX11/Vulkan visual comparison remains pending.

The subsequent requested-litMips and occupancy producer follow-ups add feature negotiation through `sevk_guest_features` / `GuestBridge.SupportedPacketFlags` (current mask 8191). Packet flag 8 copies current HDR to a guest FP16 image and generates its mip chain; flag 16 clears compute storage before dispatch; flag 32 supplies b0 from copied packet bytes. The packet remains 416 bytes, ABI 1. Compute dispatch uses reflected fixed 2D workgroup sizes, and box storage is permitted at t0. The renderer supplies copied light positions/IDs and actor bounds through `CaptureShadowInputs`; Anomaly retains selection, request policy and catalog ownership.

Guest UBO allocation now queries `minUniformBufferOffsetAlignment` directly rather than borrowing a value initialized by world pipelines. The two-pass occupancy fixture reproduced missing stamps at an unaligned second block and recovers with aligned offsets, as required by [VkWriteDescriptorSet's uniform-buffer offset contract](https://docs.vulkan.org/refpages/latest/refpages/source/VkWriteDescriptorSet.html). Guest structured uploads retain CPU bytes until replay, copy into the current fence-protected frame buffer, and keep a separate buffer for synchronous replay. Prior frames keep their original descriptor contents without a per-update device idle.

Anomaly's strict GPU lane verifies every cell of a 64³ occupancy grid for rotated/jittered depth, partial workgroups, 65 AABBs, changed box uploads and clearing. It also verifies FP16 HDR mip averages, fractional filtering and refreshed mip levels. Native tests pass 15 with one optional opaque-reference skip; both managed runtimes build. Validation layers remain unavailable. The character pointShadowAtlas/playerDepth follow-up is implemented below. The shared froxel volumeReactive producer remains an implementation gap. Loaded-world coverage, device recreation, visual comparison and performance acceptance remain pending. Anomaly's `Docs/Vulkan.md`, `wiki/Framework-gaps.md` and shader developer wiki record these boundaries.

The character atlas follow-up adds ABI-1 flags 64 (procedural geometry), 128 (packet viewport/scissor) and 256 (far clear). Copied b0 holds matrices at 0/64, float4 rectangle at 128 and uint draw counts at 144. Geometry uses the explicit geometry_vertex entry and MIN blending; image kind 6 is RGBA32F. Readback returns native texel bytes. Native validates geometry before beginning rendering. Anomaly retains producer policy; CaptureCharacter supplies opaque indexed triangles with stock homogeneous four-bone CPU skinning, world matrix and bounds. Descriptor pools support bounded six-face submissions. Guest extras now preserve inverse-view rotation. Whole-image RTX 5070 Ti readbacks cover six lights, animated poses, world boxes, million-metre observer changes, player depth, headers, resize and the real consumer helper. Both managed runtimes and native tests pass; validation layers, live-world visual/geometry acceptance, recreation and performance remain pending.

Feature 512 adds sevk_guest_create_pipeline2 and sevk_guest_submit2 for shared-volume resources. The separate 568-byte packet uses version 2 and copies eight constant payloads (max 4096 each), 48 sampled IDs and five output IDs. Pipeline contract 1 accepts extended compute/single-target resources; contract 2 uses two RGBA16F reconstruction targets. Reflected XYZ workgroup sizes drive dispatch. The shared sampler mapping is linear clamp/wrap/point at s0/s1/s2 and LESS_OR_EQUAL comparison at s5. Image kinds 7/8 are sampled D32 and R16F; readback covers base-level 3D/array texels. Missing constants/resources, aliases, duplicates and reflected format/dimension mismatches fail before queuing. Fragment/compute/transfer dependencies cover each output. The strict Anomaly GPU fixture executes the production volume kernels with explicit SPIR-V FP16 storage annotations and checks optical depth, analytic emission/transmittance/reject coverage, five-UAV/XYZ/copy behavior and shadow comparisons. Active shared renderer inputs, interval ownership/history/composite integration and live/recreation/performance acceptance remain open.

GuestBridge.SubmitExtendedBatch now exposes the native multi-pass transaction to Anomaly. Each copied object[] contains mark/compose/width/height/depth (Int32), pipeline (UInt64), outputs (UInt64[]), constants (byte[][]), sampled (UInt64[]) and flags (Int32). Up to 256 passes serialize into one native call; all constant pins live through validation/copy. Single-pass calls share this implementation. Native reserves queue capacity before committing nonthrowing moves. Invalid native and managed tails leave no valid prefix queued and retain earlier accepted work. The strict GPU fixture executes the production five-kernel chain as one batch and verifies these rejection cases; this does not imply GPU completion or active provider interval ownership. Anomaly VolumeFrameData supplies shared DX11/guest constant layouts, and the core planet snapshot no longer depends on DX11.

Feature 1024 permits guest pipeline/image factories in the real host's open-frame callback. BeginFrame opens that window; EndFrame closes it before world/guest recording. Guest image replacement retains its previous-submission idle protection, structured updates retain frame-fenced storage, and the existing renderer API mutex serializes all calls. The normal Anomaly host refuses a native library without this capability. Native smoke covers guest image creation/upload/replacement between BeginFrame and EndFrame. The strict guest fixture also creates both pipeline contracts during an open menu frame, ends that frame, then replays and checks pixels. That is resource-phase evidence, not queued-world or loaded-world visual acceptance. Shared directional view policy now lives in Anomaly's Backend/VolumeShadowViews.cs; actual generic Vulkan scene-depth capture remains to connect.

Feature 2048 adds independent guest depth views through sevk_guest_depth_views / sevk_guest_depth_ready and GuestBridge.ConfigureDepthViews / DepthViewsReady. Configure up to three guest D32 image IDs and copied camera-relative matrices before BeginFrame. Classic world draw reserved bits 8–10 select the views; bits 0–7 continue selecting stock cascades. Dedicated projection slots 73–75 follow the eight stock and 64 spot slots, and each target retains its own dimensions. Regular engine depth-material variants replay the selected world packets before GBuffer and guest consumers; scene maps never alias stock cascades. Requests are consumed once, targets clear to forward depth 1 each requested frame, and the recorded-view mask resets at BeginFrame. This is explicit world-packet replay, not automatic managed/resident/GPU scene collection or volume activation. Tests/GuestDepthGpuTests exercises the actual stock world path with an offscreen rigid caster; other geometry paths and live ownership integration remain pending.

The subsequent managed collection path adds BackendRuntime.AddSceneListener, GuestBridge.ConfigureSceneDepthViews (copied world double matrices) and CaptureSceneDepth (complete, generation, actor/draw/voxel counts, status). BeginScene cancels old requests before listeners run. The dedicated collector traverses actor and active voxel registries independently of main culling, stock shadow distance and resident/GPU ownership skips. Actual mesh ranges, skin palettes, instance streams, alpha materials and voxel constants feed the existing depth variants; main LOD state is restored. Missing models/alpha or preparation failure cancels all views. Guest-only draws are excluded from stock shadow cache signatures. Anomaly owns projection policy and target allocation. The hardware fixture now additionally uses installed main-hidden offscreen armor through the real collector, ownership flags, visibility/empty clears, provenance and missing-source cancellation. Native residency lifecycle and skinned/instanced/voxel GPU fixtures, loaded-world acceptance and full volume activation remain open.

The expanded strict lane passes 59 GPU checks, including cube/generic streams with a nonzero offset, static groups, installed astronaut palettes whose updates change depth silhouettes, and an active main-hidden voxel cell through the production mesher/cell API. Broader material/deformation/transition variants, native residency lifecycle, loaded-world acceptance and the complete Anomaly volume transaction remain pending. Validation layers are unavailable.

The shared frame owner follow-up adds feature 4096 (current feature mask 8191): extended flags 1024/2048 select before/after ordinary passes within a mark. Native catalog mask bits 0/1/2 report current recorded writes to pinned velocity/volumeReactive/reactiveMask. Reset and BeginFrame revoke validity; EndFrame consumes frame packets. GuestBridge.ResourceEpoch changes with native context creation, and CaptureVolumeScene supplies copied scene generation, double camera, render time and delta. Anomaly owns kernels, resource policy, history, interval callbacks and composition. The actual-core stock-renderer fixture now passes 268 GPU checks for analytic scattering/reject coverage, linear HDR composition/alpha, reactive merging, history, callback failure/recovery and stale-product rejection. AfterUpscale runs outside the swapchain scope; feature-4096 attachment aliases use 0xFFFF000000000010..12, disjoint from pinned A/B/C catalogs. Broader live multi-pack/world/topology, motion/material/resize, loaded-world device-loss recovery, performance and validation-layer acceptance remain open. The trace is opt-in through SE_VULKAN_GUEST_TRACE=1. Existing isolated kernel checks do not certify this integrated path.


ResourceEpoch is zero after context disposal and changes for every creation. Anomaly synchronizes all guest caches before submission, invalidates retained image wrappers, invokes device-end callbacks and rebuilds cloned CPU uploads. The 268-check actual-core fixture destroys the original scene/device, restores textures, mip volumes, structured/celestial data and array textures on a fresh context, and checks exact shader pixels. It preserves producer requests, safely falls back while the first replacement frame initializes stock HDR, then resumes analytic volume output with fresh history. Empty occupancy and spectator atlas/depth pixels contain no stale device data. Validation layers remain unavailable; dynamic-resolution and loaded-world recovery are separate acceptance gates.

The snapshot follow-up separates HDR and tone/upscale images, retires replaced snapshots with the existing frame-slot fences (or synchronous replay completion), and uses world render dimensions for HDR at AfterUpscale. The actual-core lane now passes 268 checks, including simultaneous distinct HDR/tone inputs and fractions 1, .5, .75, 1 through real stock tone mapping. Full volume-owner DRS/history, vendor upscale, loaded-world recovery and real multi-pack/topology remain separate gates. Native Release passes 15 tests with one optional reference skip; no validation-layer coverage is claimed.
Stage/provider follow-up: the lane now passes 268 checks. Shared volume binds remain unavailable through AfterAtmosphere fullscreen work, matching DX11 publication; the actual BeforeTonemap observer sees merged volume motion. Production FinalFrontier Fog and VolumetricClouds sources run with controlled mipmapped noise and 64x64x2 weather: every froxel passes extinction composition, both intervals commit/revoke/recover, and weather updates remove clouds while preserving fog. Texture, mip-volume and structured uploads reuse IDs rather than abandoning allocations. This does not exercise game plugin adapters, live gas topology, full volume-owner DRS/history or loaded-world performance.
The current lane passes 268 checks with validation_enabled=1 and zero Khronos validation errors. The runner automatically discovers Native/build/validation/Bin when VK_LAYER_PATH is unset and enables synchronization validation when VK_LAYER_ENABLES is also unset; caller choices remain authoritative and no global settings change. Volume-owner tests vary fractions .5/.75/1 and output 95x73, check partial grid dimensions and render-sized playerDepth/litMips, verify automatic history rejection/recovery, and restore the original output. Native guest frame dimensions now use the planned world extent before EndFrame; fresh sampled images clear and transition across all mips/layers, without claiming a produced catalog entry. Postprocess images now support transfer-source snapshot copies. All 16 canonical native tests pass with the private layer enabled. Earlier validation-disabled evidence is historical. Loaded-world/plugin-adapter/vendor-upscale, actual device-loss fault and performance coverage remain separate.
## Resource and execution transport — 2026-10-21 candidate

Native guest feature bit13 adds a size/version-checked 48-byte resource command:
image/pipeline release and queued float clear. Existing ABI-1 pass/frame layouts
remain unchanged. Matching target creation preserves content; resizing retains
the public image ID and retires the replaced allocation on timeline completion.
Partial pipeline creation destroys its already-created variants on failure.

Feature bit14 adds a separate checked execution-status query: pipeline creation
reports zero executions; successful draw/dispatch recording advances a count
and frame index, and timeline values report submission completion. This does
not turn registration or compilation into execution evidence. DX11 exposes
corresponding recording status through Anomaly without claiming completion.

The native suite passes all 17 tests with the validation layer enabled. Its
previously skipped opaque-reference GPU test required a bounded dependency fix:
only derived OLD fade-dependent depth casters read stock DistanceFade. Those
casters retain the strict reflected-layout check; the independent reference
geometry has no stock frame dependency. The actual-core repaired baseline
passes 274 checks with validation enabled and zero reported errors.

Prepare allocations/retirement before queuing passes. A release of a resource
already referenced by an open-frame packet is refused. General immutable
shader-generation activation and full matched live parity remain pending.

Feature bit15 carries the shared environment snapshot in a checked96-byte
packet. It is accepted only during the current open allocation window with a
matching frame index. The Anomaly adapter computes raw light, safety and planet
radii; stock Vulkan lighting remains unchanged. Native fallback direction is
negated and normalized. b6 includes zero safety, planet and skip values. The
actual-core fixture explicitly captures each frame, matching the production
callback;302 depth/volume/recreation checks pass with validation enabled and
zero reported errors. Full Windows adapter acceptance remains open.

Feature bit16 closes the output-size fullscreen path: offscreen consumers
snapshot tone/upscale sources, and actual AfterUpscale work receives a renderable
output even when vendor services are off. The default path uses bilinear
scaling and is allocated only for requested output consumers/writers. The
owned HDR history producer does not trigger it. Display targets now include
color-attachment usage. Upscale sentinel readback exposes the completed FP16
output for deterministic checks.

Anomaly isolates pass output, freezes previous-frame aliases, composes using
the DX11 equations, and finishes Chain per slot. The independent GPU equation
gate passes2,800 pixels. The actual-core324-check lane verifies output size and
final Chain color at50/75/100% in synchronous and pipelined native recording,
with validation enabled and zero reported errors. The native17-test suite also
passes with validation. Broader Windows live visual/performance acceptance is
still open.

Feature bit17 advertises portable render-target commands, including R16_FLOAT
graphics pipelines. The existing ABI-1 pass packet is unchanged. Anomaly queues
portable clear/copy/fullscreen/velocity commands before native recording and
uses the same native resource ownership/retirement rules. Ordinary reactive and
velocity participation use Anomaly's DX11 helper shaders. Portable HDR values,
negative alpha, odd-sized FP16/R16 targets and masked velocity have GPU readback
evidence with synchronization validation enabled and zero errors. The current
actual-core scene/recreation suite passes329 checks; the native17-test suite
passes without skips when the private validation layer is configured. This
does not close loaded-world adapter/vendor or performance acceptance.

Stage6 compiler foundation (activation still pending): ShaderSourceGeneration
copies virtual source bytes and authenticated stock hashes. IncludeMirror
authenticates pristine stock inputs before replacing source, resolves relative
includes against captured overlays, and retains original dependency hashes for
GPU-owned/HBAO adapter authentication. Cache identity includes every captured
pack source and pack identity as well as dependencies/compiler/tool hashes.
Library DerivedRequest authenticates the selected stock module and generation.
The compiler copies request collections before work and refuses mixing a stock
batch with a different source generation. The36-check compiler gate covers
relative include precedence, copied bytes, stock tampering/cache hits, traversal,
complete generation identity and preserved GPU-owned authentication. The full
managed Release build passes for net48/net10. Native owner activation, named
stage execution evidence and same-invocation attachments remain open; this
foundation does not change active stock shaders by itself.

The follow-up gate now passes39 compiler checks, including .h headers, recorded
generation provenance and refusal of active includes outside the immutable
snapshot. Captured GPU-owned stock vertex/pixel variants preserve authenticated
base provenance and indexed interfaces; comment-only overrides produce identical
SPIR-V. These are compiler/interface checks, not complete stage raster evidence.

A captured-pack GPU fixture exposed a separate format bug in the legacy
resource-free fullscreen path: it built only RGBA8 while drawing FP16 targets.
All resource-free programs now use the format-aware bus pipeline variants. The
private isolated build passes17 native tests, captured HDR/negative-alpha pixel
execution, the current full pack pipeline fixture and329 actual-core checks,
with synchronization validation enabled and zero errors. Fixture environment
ANOMALY_TEST_NATIVE_DLL selects that binary without replacing the normal build
or deploying to the game profile. Full named-stage activation and same-draw
attachments remain unimplemented and are reported as unsupported by Anomaly's
capability query.


Native bit18 (262144) advertises format-aware owned-raster generations. ABI-1
layouts stay compatible; Anomaly requires this bit and bit13 before preparing
replacement generations, with an actionable refusal on older hosts. Native is
still solely responsible for pipeline/image lifetime and submission retirement.
The initial Anomaly-owned raster subset atomically activates CameraVelocity,
LinearDepth/HiZ and HistoryColor, including the shared fullscreen vertex.
Stock postprocess/geometry/etc. owner activation and full attachments remain open.

The coordinated isolated native build passes17 tests; the actual-core suite
passes355 checks with synchronization validation and zero errors. This includes
real provider include capture and owned-stage synchronous/pipelined replacement
with an outstanding submission, target preservation, rollback and restoration.
Loaded-world/vendor/performance acceptance remains open.

The Geometry slot (2027-01-01) adds `sevk_guest_submit_geometry` and `GuestBridge.SubmitGeometry` / `DrawsGeometry`. Instances with the guest's own vertex and pixel shader draw into the G-buffer, depth and motion, right after the game's solid objects and before light. A guest pipeline whose pixel shader writes targets 0 to 3 is built for this. The draws are left out of replayed frames, camera pictures and shadow maps. There is no feature bit: managed code probes the export, so an older native library answers `DrawsGeometry` with false.

The Simulate slot (2027-01-01) adds `sevk_guest_submit_simulation` and `GuestBridge.SubmitSimulation` / `Simulates`. An image created with format 9 is a storage buffer that stays on the GPU (width in bytes) and keeps its contents between frames; it is filled with zeros before its first use. A compute pipeline of the classic contract writes it at u0 and runs once per frame before the pack geometry, which can read it. A simulation is never replayed, or it would run twice. Anomaly's `GuestRuntime --gpu --portable-gpu` checks it over several frames.
