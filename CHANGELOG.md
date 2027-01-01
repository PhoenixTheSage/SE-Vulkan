# SE-Vulkan changelog

## 1.14.0 — 2027-01-01

- Plugins can draw their own particles through Anomaly.
- When drawing a frame fails, the game stops with the error in its log. Until now it could freeze without a word, because other threads waited for the failed frame.
  - Diagnostics: `SE_VULKAN_DEBUG_LAUNCH_FAIL=N` and `SE_VULKAN_DEBUG_RECORD_FAIL=N` make the Nth frame fail on purpose, in its launch or in its recording.
- A model file that changed on disk is read again when the game asks for it (`CreateRenderEntity` with `forceReload`), as on DX11. Until now the first version stayed until the world closed.
  - The old model stays in graphics memory until the GPU scene no longer lists it. Freeing it earlier could stop the renderer ("resident stock geometry generation disappeared") soon after a model was replaced. `SE_VULKAN_GPU_OPAQUE_HELD_MESH_MB` (default 256) sets how much may wait before the scene is rebuilt to free it.
- Plugins that draw through Anomaly can tell which game frame is being drawn, so moving things they add stay in place on moving ships.
- The game's render overrides for clouds and atmosphere work on Vulkan, so a plugin that draws its own clouds can hide the game's.
- Planet clouds have the same thickness as on DX11. Their transparency was read without its color curve, so thin cloud and cloud edges were drawn too strongly: the night sky was up to twice as bright as on DX11, and day clouds were too large.
- Fix a rare stop of the renderer ("opaque commit exceeds immutable batch capacity") when objects vanished and new kinds of objects appeared in the same frame, for example on arriving somewhere else at speed.
- Fix a renderer stop ("invalid resident pose bounds" or "non-finite environment constant") on leaving a survival pod or switching to third person in it. The game sends a camera that is not a number for one frame there; the last valid camera and object places are now kept for that frame.
- Fix two renderer faults: rock motion could be read from data the next frame was already replacing, and a texture that a plugin updated during a frame could reach the graphics card after the frame that uses it.
- Fix the motion of asteroids and planet ground while the camera moves: it held the camera's turning and not its movement, on Vulkan only. DLSS, FSR, Ray Reconstruction and every other effect that uses last frame's picture smeared rock or dropped its history while walking or flying.
- Save thumbnails, blueprint pictures and enlarged screenshots work on Vulkan; the renderer refused all three. Thumbnails and blueprint pictures leave out the HUD and are written as JPEG when the game asks for it. A 2x, 4x or 8x screenshot draws the world at that size, without DLSS or FSR and, as on DX11, without the HUD; the game stands almost still for a moment while it settles. If the size does not fit in graphics memory, the largest that fits is saved.

## 1.13.0 — 2026-12-28

- Ray-tracing plugins can ask for the scene distance they need (128 to 1024 m, default 256); the distant-sun map follows it.

- Fast flight with ray tracing no longer stalls while objects change detail: ray meshes are made by workers, and the last ones stay until the new ones are ready. Rock changes its detail in the ray scene all at once.
- Smoother frames with ray tracing on: small ray meshes are built together on the graphics card, old ones are released a few at a time, new objects are taken in over several frames, and the capture makes much less garbage.
- Ray Reconstruction sets up the two resolutions it moves between when it starts, so changing no longer stalls the game for 35 to 40 ms.

- Fix the sun disc of sky packs such as Final Frontier standing on the opposite side of the sky from the light.

- Ray-tracing plugins can ask for a distant-sun depth map: shadow casters from 224 m to 32 km towards the sun, refreshed about once a second over several frames.

- Ray-tracing plugins receive each block's paint and color, so glowing strips and bounced light have the block's color.

- Voxel textures keep output-resolution detail under DLSS and FSR. Variable-rate terrain shading (on by default) shades low-contrast tiles at 2x2, which samples one mip coarser and cancelled the upscaler's mip bias: at DLSS Performance, asteroids lost the whole correction and were shaded at a quarter of the output width and height. Coarse shading now pauses while an upscaler renders below output size and resumes at native resolution.

- The upscaler mip bias also applies to upscalers that plugins register with `sevk_register_upscaler`; it covered only DLSS and FSR.

- Frame generation shows the generated frame before the real frame it leads to, with the real frame half a frame interval later. It was presented after the real frame, without pacing, so motion stepped back once per frame. A worker thread now presents both images. While generating, a frame's commands are submitted in two halves and the held real frame is presented between them, because a present blocks until GPU work queued after it has finished. Frame generation uses mailbox presentation; immediate mode, which is much slower in a window, needs the tearing option. The swapchain gets three spare images while generation is requested and returns to its ordinary form when it is switched off.

- Generated frames keep the HUD at the right scale (sprites used an unset logical size), include passes that guests draw after upscaling, and cost nothing while generation is idle: with VSync, or when the game alone fills the display, no history is copied and motion is not drawn for it. The refresh decision uses the smoothed frame interval and the monitor the window is on.

- Ray-tracing plugins can run DLSS Ray Reconstruction through the tenant session (commands 11 and 12), sharing the renderer's NGX instance with DLSS.

- Fix an access violation at exit after DLSS had run: the driver's NGX device shutdown damaged the Vulkan device object before it was destroyed.

- Uploads from a thread without a Reflex output join the open upload batch instead of failing with "Reflex upload batch crossed output owners". Two different outputs still cannot share a batch.

- `sevk_restart_guest_history` drops temporal history for the open frame only. Anomaly uses it when a pack first requests a temporal product, which used to cost two frames of history on Vulkan and one on DX11.

- Publishing the compiled stock shader catalog retries for about 1.3 seconds when Windows refuses the folder rename because another program briefly holds a file in it open. A single refusal used to discard the whole compile.

## 1.12.0 — 2026-12-21

- Shorter shader staging paths on Windows. DXC cannot open paths of 258 characters or more, and every staged include sits under `%TEMP%\sevk\<cache>\<folder>\<job>\rootN\`. Job and snapshot folders were `Jobs\<32-digit guid>` and `Snapshots\<32-digit guid>`; they are now `j\<process>-<n>` and `s\<process>-<n>`, about 28 characters shorter. With Anomaly's cache layout an owned-stage include reached 262 characters under the default `%TEMP%` (the HDR tenant grade failed to compile in GuestDepthGpuTests), and a player with a longer user name or `TEMP` path could hit it in game. Together with Anomaly's 16-digit cache folders the same include is now about 186 characters. `rootN/` stays, because cached shader metadata records it. ShaderCompilerTests builds again (it lacked the voxel indexed adapter sources) and passes 48 checks.

- Temporal history ends on a camera cut. The guest frame's `history_valid` was 0 only on the first frame or after an explicit invalidate, so DLSS, FSR and guest temporal packs kept history through teleports, camera-block switches and first/third-person toggles. It now drops for a frame on a camera jump over 40 m, a turn past acos 0.82 (about 35 degrees), a vertical FOV change over 0.04 rad, or a new render size: Anomaly's shared `TemporalCut` rule, which DX11 applies too. On a cut the previous view-projection is the current one, as on DX11. `NativeBackend.BeginFrame` now passes the absolute camera position for this rule (it sent zeros); the guest frame's camera translation and delta stay zero, as before. GuestDepthGpuTests `--jitter-only` checks each threshold from both sides.

- DLSS: changing the model (preset) now takes effect without a restart. The NGX instance was kept when the feature folder was unchanged, so the new preset hint was never written and the feature was not recreated. The hint is now re-applied and the feature is recreated when its preset differs, as DX11 SE-DLSS re-runs SetMode.

- DLSS: a refused NGX init (old driver, missing exports, no super sampling) is session-hard for that request, as on DX11, instead of re-running `NVSDK_NGX_VULKAN_Init` every 60 frames. `sevk_ngx_debug` reports it as `hard=1`, which SE-DLSS uses to fall back.

- DLSS: history resets when the motion source switches between Anomaly velocity and renderer motion, as on DX11. `sevk_ngx_debug` adds `frame`, `source` and `reset` so Show Status no longer prints placeholders.

- Pack-owned upscalers: `sevk_register_upscaler` takes a callback for an Anomaly upscale owner id. While that owner holds the claim (and neither NGX nor FSR is enabled), the renderer calls it once per world frame between AfterTonemap and AfterUpscale with the command buffer, device handles, color/depth/motion/reactive/output images, jitter, motion scale, frame time and reset, and composes its output like DLSS. It can also set the render fraction. Before, only DLSS (`se-dlss`) and FSR could upscale on Vulkan. Managed: `GuestBridge.RegisterUpscaler` / `UpscalerServices`. The `--jitter-only` lane runs a callback through Anomaly's facade with validation on (127 checks, zero errors).

- Guest frame service flags carry only the display request bits 1/2/4/16. Display bits 32 (tearing) and 64 (low latency) used to leak in, so service bit 32 (display grade ran) read true whenever tearing was requested. New service bit 128: the upscale owner wrote `upscaledColor` in the last recorded frame; Anomaly reads it per frame.

- Docs: `Postprocessing.md` described upscaling as bilinear only. The FSR depth input comment wrongly called the depth image R32 color; it is D32, and the read-only R32 description is recorded as open until an FSR evaluate lane runs with validation.

- Wave (subgroup) and 16-bit compute variants of the GPU-opaque reference and variable-rate shading compute passes, opt-in with `SE_VULKAN_WAVE_COMPUTE=1`. The device enables subgroup size control, full subgroups and `shaderFloat16` when supported, and compute shaders may then use subgroup and Float16 capabilities. Each variant checks that subgroups cover contiguous group lanes, and otherwise falls back to the groupshared code in the same dispatch. It stays off because it measured no gain: on planet-1500 (two interleaved GPU-timed pairs) the opaque pass took 0.0636/0.0631 ms against 0.0623/0.0617 ms off, and the shading-rate pass 0.0245/0.0244 against 0.0247/0.0245 ms. The GPU opaque reference (137,187 checks) and VoxelGpuTests (138) pass with zero validation errors either way. See `Docs/Plan-2026-12-21-PushDescriptors-WaveFp16.md`.

- Descriptor writes are batched (`SE_VULKAN_DESCRIPTOR_BATCH=0` turns it off). Every plain `vkUpdateDescriptorSets` write is copied into a per-thread queue, and the queue reaches the driver as one call before anything that uses or frees a set: a bind, a pool reset or free, ending a command buffer, a submit, destroying a view, sampler or buffer, a job or stage hand-off, and the return of every exported call. Writes keep their order, so the result is the same as before. Hangar camera, two interleaved pairs: driver descriptor calls 482 against 3,145 a frame, recording owner 3.40/3.41 against 3.59/3.55 ms (about 0.16 ms less render-thread time), with most of the saving in lighting and post recording (0.63 against 0.77 ms). VoxelGpuTests (138) and PostprocessGpuTests (245) pass with zero validation errors. An earlier build without the flush on export return crashed while loading: writes queued during one exported call reached the driver after their set's pool had been reset.

- Variable-rate voxel shading (`VK_KHR_fragment_shading_rate`), on by default through the new *Variable-rate terrain shading* setting: a compute pass turns each frame's lit scene into a 16x16-tile rate image (2x2, 2x1, 1x2 or full rate by local contrast) that the next frame's voxel G-buffer pipelines apply; all other geometry stays at full rate. Planet-1500: voxel pass 0.62 to 0.57 ms, GPU frame about 0.03 ms shorter, p50 unchanged (CPU-bound). In-flight screenshots (`SE_VULKAN_FLIGHT_SHADING_AB=1`: asteroid, night and sunlit planet holds, plus a sunlit pass replayed per arm while moving) differ from full rate less than full rate differs from itself, at limits 0.05 and 0.10. Untick the setting, or set `SE_VULKAN_SHADING_RATE=0`, to turn it off; `Run-Isolated.ps1 -CompareShadingPixels` captures paired paused screenshots. Vulkan only. See `Docs/Performance-2026-12-20-VariableRateShading.md`.

- Shadow cascades draw resident voxel cells from resident per-part commands: the stock voxel shadow pipelines (52, 53) get a draw-index twin and each cascade draws one indirect call per page (about 17 calls for about 3,250 parts a frame on Pertam). Planet-1500: about 0.17 ms less render-thread time, about 0.65 ms less cascade-worker CPU, p50 2.91 against 2.94 ms, for about 0.008 ms of GPU time. `SE_VULKAN_VOXEL_SHADOW_RESIDENT=0` keeps the per-draw cascades. See `Docs/Performance-2026-12-20-VoxelShadowResident.md`.

- The DLSS motion-vector actor history is built on the GPU (`gpu_opaque_reference_motion_cs`) from the actor buffer the GPU scene already uploads; actors that changed index are matched through a GPU key hash. The render thread no longer walks the 8,000 actors. DLSS Quality planet-1500 p50: 2.82/2.77 ms against 2.91/2.99 ms with the CPU history, for about 0.01 ms of GPU time. `SE_VULKAN_MOTION_GPU_HISTORY=0` keeps the CPU path. Vulkan only (native replay code; DX11 motion comes from Anomaly). See `Docs/Performance-2026-12-20-DlssMotionReplay.md`.

- DLSS no longer doubles CPU frame time. The motion-vector actor history (`prepare_indexed_motion`) took 2.5 ms of render-thread time per frame on Pertam: it rebuilt a hash map of every GPU-scene actor and reclassified every family's parts each frame. It now keeps a flat per-slot history, caches family classes behind a GPU-scene epoch, and runs the per-actor pass on job workers during GBuffer recording (`SE_VULKAN_MOTION_ASYNC=0` keeps it on the render thread). DLSS Quality planet-1500 p50: 5.19 to 2.94-3.01 ms, against 2.61-2.68 ms without DLSS. See `Docs/Performance-2026-12-20-DlssMotionReplay.md`.

- Measured bindless voxels in game with DLSS motion vectors on: 0.61 ms off the frame (p50 5.19 against 5.81 ms) for about 0.047 ms of GPU time. The same runs show the object-motion replay taking 2.45-2.66 ms of render-thread time per frame for about 28 draws, which is most of the motion-vector cost. `Run-Isolated.ps1 -BenchmarkDlss <dll>` (with `-HudDlssProject` and `-BenchmarkAnomaly`) runs the flight with DLSS selected in the private profile.

- Bindless voxels are now the default (`SE_VULKAN_VOXEL_BINDLESS=0` turns them off; `SE_VULKAN_VOXEL_INDEXED=0` turns every voxel twin off). CPU-bound frames gain 0.3-0.5 ms on the render thread; GPU-bound frames pay about 0.06 ms in the voxel G-buffer. An indexed-against-off GPU pair attributes about 0.026 ms of that to the storage-buffer object read. Velocity frames keep the path: velocity pipelines on grids or characters no longer turn it off, and a pack's voxel G-buffer owner (velocity or not) gets a bindless twin compiled from its own source with each owner generation (`VoxelResidentVelocity-1` derives each part's currToPrev rows from this and last frame's object blocks). `Tests/GuestDepthGpuTests --voxel-owners-only` covers both cases (61 checks). Vulkan only. See `Docs/Performance-2026-12-18-VoxelDrawIndex.md`.

- Resident voxel main view with bindless voxel materials (opt-in when added; default since the entry above) (`SE_VULKAN_VOXEL_BINDLESS=1`, implies the voxel draw-index twins). A voxel recipe's indirect command is built once when it validates and kept in its recipe brief. Each voxel material group takes one of 128 bindless slots: the twins (contract `VoxelResidentMaterials-3`) read the group's texture arrays from set 3 binding 129 and its constants from set 3 binding 6 (128 uniform blocks of 30,720 bytes), with `firstInstance` packing the object offset (24 bits) and the slot (8 bits). Main-view cells whose parts are all resident are copied into about nine buckets per frame (pipeline, undithered, geometry page; near to far within each) and drawn by one `vkCmdDrawIndexedIndirect` per bucket at the start of phase 0. Their per-part draws leave the main selection but still feed cascades, probes and spot shadows. Frames with a velocity pipeline keep the per-draw path. Four interleaved planet-1500 runs: p50 2.60/2.48 ms on against 2.62/2.61 ms off; the recording thread spends about 0.28 ms less per frame (old-main wait 114 µs → 0, old-main entries 36 → 2 µs). The cell job wait grew about 40 µs and the cascades lap about 35 µs. GPU time not yet measured. `Tests/GpuOpaqueStockShaders --voxel-resident` checks the 12 bindless twin stages; `Tests/VoxelGpuTests` with the variable set draws two material groups in one indirect call with the per-draw pixels, under validation. Vulkan only. Write-up and the path to a default in `Docs/Performance-2026-12-18-VoxelDrawIndex.md`. Default checks: velocity voxel owners fall back to the per-draw path with exact colour and motion, all three voxel quality tiers keep exact pixels, and stock content uses one bindless group (new `voxel bindless groups` counter). A GPU-timed interleaved pair shows the cost that keeps it opt-in: planet-1500 p50 2.61/2.65 against 2.97/2.94 ms, but the GPU frame grows about 0.085 ms (1.575 against 1.49 ms) in the voxel G-buffer, with the same geometry. Asteroid legs are neutral. Fixed for this path and the indexed prototype: after a pack voxel owner unregistered, the stock-restore generation rebuilt pipelines 20/21 without their draw-index twins; native now reinstalls the last twins. `Tests/GuestDepthGpuTests --voxel-owners-only` gains resident-cell fallback checks and `Tests/VoxelGpuTests` gains tier-switch checks, both in bindless mode. The material constants then moved from a storage buffer to an array of 128 uniform buffers (contract -3; needs `shaderUniformBufferArrayDynamicIndexing`): a second GPU-timed pair narrows the GPU cost to about 0.066 ms (voxel mark 0.631/0.608 against 0.563/0.561 ms) with p50 2.59/2.55 against 3.05/2.86 ms, so it stays opt-in; the rest of the cost is not yet explained.
- Prototype, opt-in and off by default: voxel draw-index (`SE_VULKAN_VOXEL_INDEXED=1`). The stock voxel G-buffer pipelines (20, 21, every quality tier) get a twin compiled from the installed source, which reads its `Object` block from the frame's object buffer at `InstanceIndex * 16` (set 3, binding 128; `VoxelIndexedShaderAdapter`, contract `VoxelIndexedObjects-1`). Consecutive main G-buffer voxel draws with one material set then record as one `vkCmdDrawIndexedIndirect`. Velocity, guest-owned, cascade, probe and spot voxel draws keep the per-draw path. It merged about 2,650 voxel draws a frame into 30 indirect draws (with near-to-far window grouping, `SE_VULKAN_VOXEL_INDEXED_WINDOW`) or into about 460 (submission order), and halved the old-main worker wait (about 120 → 60 µs). But building the commands on the cell-emission job cost more than recording saved: interleaved planet-1500 p50 2.69/2.63 ms on against 2.68/2.49 ms off. It needs resident per-part commands and bindless voxel materials to pay off; see `Docs/Performance-2026-12-18-VoxelDrawIndex.md`, which also covers stress scenes (helps voxel-heavy scenes only; grid- and block-heavy scenes are limited by the build thread). Vulkan only: D3D11 has no multi-draw indirect. `SevkVoxelCellStats` grows to 192 bytes with indexed run totals; older sizes are still accepted. `Tests/GpuOpaqueStockShaders --voxel-indexed` checks the twin stages; `Tests/VoxelGpuTests` with the variable set compares the indexed and per-draw paths pixel for pixel. The GpuOpaqueStockShaders test project builds again (a headless stub for the startup splash progress).
- The world draw sort scatters draws into (phase, stock-key validity, pipeline) buckets in index order and sorts only the buckets whose order needs it (stock keys, NEW groups, mesh decals, models by mesh and material) with the same comparator; voxel buckets are already in their final order. If a phase's mesh-decal pipelines straddle a non-decal pipeline, the comparison sort runs instead. At 1500 m/s, about 4,150 draws a frame, the sort fell 131 → 49 µs and the sort lap about 236 → 154 µs. Four clean paired planet-1500 runs (the machine was busier than earlier in the day, so both arms ran near 3.0 ms): bucket against comparison 3.00/3.00/2.98/3.00 against 2.99/3.14/3.05/3.06 ms. `SE_VULKAN_BUCKET_SORT=0` uses the comparison sort; `SE_VULKAN_SORT_VERIFY=1` also runs std::sort and throws if the orders differ (clean across the GPU lanes and a full 1500 m/s run). The recording report gains sort key, compare, sort and save counters.
- A shadow cascade with many casters records in up to four chunks on separate workers, each into its own secondary command buffer executed in order inside the cascade's rendering scope, so the GPU draw order is unchanged. At 1500 m/s one cascade held about 1,250 voxel casters and took 445 µs on one worker while the recording thread waited about 300 µs for it; split, the wait is about 90 µs and the cascades lap about 130 µs (from about 320). Four paired planet-1500 runs, whole against split: median 2.63/2.62/2.61/2.61 → 2.53/2.59/2.57/2.52 ms, average fps 289/297/293/298 → 304/298/301/305. `SE_VULKAN_CASCADE_CHUNKS=1` records each cascade whole; `SE_VULKAN_CASCADE_CHUNK_DRAWS` (256) sets the fewest draws per chunk. The recording report (`SE_VULKAN_RECORD_TIMING`) now carries cascade join, worker start and run counters.
- Foliage draws share descriptor sets. The per-draw object constants (binding 2) are a dynamic uniform buffer in the stock and generation foliage layouts, so all draws with the same kind, color and normal arrays bind one set at their own offset. A 1500 m/s planet frame builds about 4 sets instead of about 400, and the foliage recording lap falls 287 → 144 µs. Four paired planet-1500 runs, one set per draw against shared: median 2.71/2.74/2.75/2.85 → 2.59/2.56/2.62/2.69 ms, average fps 284/280/280/268 → 299/296/290/286 (DX11 about 2.30 ms, 236 fps). `SE_VULKAN_FOLIAGE_SHARED_SETS=0` returns to one set per draw. A generation shader that does not read binding 2 binds with no dynamic offset.
- GPU opaque selection skips its per-actor fade-caster scan (one thread walking every part of its family) on frames with no spot view, the only reader of its result (`SE_VULKAN_GPU_OPAQUE_FADE_SCAN=1` always scans). The scan sat in a 2.5 µs stage, so planet hold is within noise: four pairs, scan 1.73/1.59/1.60/1.61 against skip 1.56/1.65/1.55/1.57 ms (pair 1 was disturbed). Planet-hold present bubble write-up and the experiments that failed to remove it: `Docs/Performance-2026-12-18-PresentBubble.md`. Our frame is the GPU frame plus about 0.3 ms, against DX11's 0.07 ms; the driver's present call holds the queue about 165-185 µs after the GPU finishes, in windowed and exclusive fullscreen alike, and an early cull submit on a second queue did not help. DXGI-interop presentation is the remaining lever.
- Cut planet-hold GPU and recording work. The final compose into the swapchain skips its full-resolution depth write when nothing in the swapchain pass depth-tests (no frame meshes, depth-tested debug lines or output billboards; `SE_VULKAN_COMPOSE_COLOR_ONLY=0` always writes it). The GPU-opaque cull clears only the groups it indexes, not the buffer's growth headroom (6.5 → 4.3 MB a frame on Pertam). The spot-shadow pass skips its caster filter when no spot light is enabled. Four paired Pertam planet-hold runs: median frame 1.64/1.65/1.63/1.65 → 1.62/1.60/1.59/1.61 ms; GPU frame about 1.29 ms. Diagnostics: `SE_VULKAN_GPU_OPAQUE_SKIP_MASK` skips cull stages or clears (wrong output, timing only); the recording report times the present's GPU wait and call (`present gpu wait us`, `present call us`) and the join before the submit. Findings: a fixed 65-70 µs GPU interval lands in whichever cull stage runs there, whatever that stage's work, consistent with another GPU client time-slicing right after the present; the present call holds the frame queue about 165 µs after the GPU finishes, and the next submit waits for it. Presenting on a second queue (3.1 ms median), deferring the present to the next submit, presenting without its semaphore, immediate against mailbox, and present overlap mode 2 (2.4 ms) all failed to remove that wait.
- Cut recording-thread CPU on planet hold. The transparency shadow constants are built in a local block and copied to their mapped buffer once, instead of being cleared and summed in place (reads of that write-combined memory made the CSM constants lap 82 µs; now 3 µs). Sprite batches skip scissor, pipeline and descriptor binds that repeat the bound state (sprites lap 82 → 38 µs). The barrier census (`SE_VULKAN_BARRIER_CENSUS=1`) now counts barriers: it chains into the frame profiler's own barrier wrapper, which had overridden it. Four paired Pertam planet-hold runs: median frame 1.65/1.64/1.64/1.65 → 1.63/1.62/1.63/1.64 ms. Batching the postprocess and HBAO descriptor writes into one update per set made no difference and was dropped.
- The shadow cascades render straight into the layers of the CSM array the stock transparency shaders sample, as DX11 does, instead of into separate images copied there every frame (`SE_VULKAN_CSM_ALIAS=0` restores the copies). Each cascade image is a non-owning layer view of the array, and its barriers cover only its layer. Planet-hold GPU frame 1.387 → 1.325 ms; three paired Pertam planet-hold runs: median frame 1.72/1.92/1.71 → 1.64/1.66/1.65 ms. Diagnostic: `SE_VULKAN_BARRIER_CENSUS=1` counts pipeline barriers, and those that wait on or block all commands, per frame mark in the GPU pass report.
- Cut the planet-hold GPU frame 1.463 → 1.387 ms (DX11 about 1.03 ms). Three paired Pertam planet-hold runs per step: median frame 1.77/1.77/1.77 → 1.74/1.72/1.73 ms with lean bloom, then 1.74/1.74/1.74 → 1.71/1.71/1.69 ms with lean HBAO. Each can be switched off:
  - Bloom (`SE_VULKAN_POST_LEAN_BLOOM=0`): one barrier discards every bloom target into attachment layout, and each pass then publishes only to fragment and compute reads, instead of two full ALL_COMMANDS barriers around each of about ten small passes. Bloom 0.099 → 0.053 ms (DX11 0.042 ms).
  - HBAO (`SE_VULKAN_HBAO_LEAN=0`): the same for HBAO's intermediates, which only HBAO reads; one barrier also carries the G-buffer inputs' memory dependency. The final AO target keeps its full transitions for its readers. HBAO 0.197 → 0.171 ms (DX11 0.153 ms).
  - GPU opaque selection: scatter and emission add the scan's block offsets themselves, which removes a pass over every group (`SE_VULKAN_GPU_OPAQUE_FOLD_OFFSETS=0`), and the count scan writes only filtered or non-empty groups. Stage 6 15.5 → 0.3 µs; stage 1 83 → 75 µs. A wave-intrinsic scan made no difference and was dropped.
  - Diagnostics: the GPU pass report gains finer marks (resident culling, probes, CSM copies, HBAO depth/slices/blur, bloom, tonemap, FXAA) and the resident compute's per-stage times with actor, part and view counts (`SE_VULKAN_GPU_OPAQUE_TIMING=1`). The harness times DX11's own profiling blocks per pass on the GPU (`SE_VULKAN_FLIGHT_DX11_PASSES=1`, written to `dx11-gpu.json` as `Passes`).
- Moving grids' child parts no longer go through the managed GPU commit when their root's pose already carries them. A transform notice that reaches a part only through its root (SE dirties children through our recursion, and raises the move only on the root) marks the part's native pass and cell pose dirty but not its GPU actor, as long as the part is GPU-owned, bound to its root pose and has no binding, appearance or fallback change pending; a direct notice still dirties it in full. About 326 parts a frame take this path on Pertam planet hold. CPU detail run: build thread 1.92 → 1.75 ms, GPU actor commits 0.27 → 0.10 ms, native pass commits 0.30 → 0.15 ms; the launch thread's wait on the previous recording rose 0.37 → 0.99 ms, so recording and the GPU now pace the frame. Three paired plain runs: median frame 1.77/1.77/1.78 → 1.77/1.79/1.77 ms, average 527 → 532 fps (`SE_VULKAN_GPU_ROOT_CARRY=0` commits every dirty part). `SE_VULKAN_GPU_ROOT_CARRY_VERIFY=1` sends carried parts through the full commit and counts those that needed a real update: 0 of 16.9 million over a six-leg flight run.
- Cut the GPU scene's per-frame queue on the build thread, which paces the planet-hold frame (a 300 µs delay there added 0.24-0.31 ms to the frame; on the launch thread or recording about 0.1 ms). Three paired Pertam planet-hold runs against the previous native library: median frame 1.85/1.81/1.83 → 1.77/1.78/1.78 ms (DX11 about 1.10 ms). The queue call 0.32 → 0.19 ms a frame:
  - Every material slot (texture capacity) was checked against the texture table each frame, about 50 µs; it is checked again only after a texture removal or a material change.
  - Moving grids recompose a few hundred child poses a frame. With the topology unchanged, the queue reads the registry's changed records in place instead of copying each (about 80 µs); the dirty set is a flat list marked per slot instead of a node set; family and source lookups use hash maps.
  - Diagnostics: `SE_VULKAN_DEBUG_SPIN_A_US`, `_B_US` and `_RECORD_US` busy-wait in build stage A, stage B and recording to find the frame's critical path; the harness reports the queue body and its parts (`QueueBody`, `QueueChanged`, `QueueApply`, `QueueChangedActors`) and the GPU commit loop's prepare, root-skip and update counts. The plugin reads all native GPU-scene timers (it read 46 of them, missing `AppendFamilies`).
- Cut the rock-field hitches. Paired Pertam rock flights (three Vulkan/DX11 pairs): Vulkan's worst frame per leg 60-124 ms → 11-30 ms (DX11 7-24 ms), with no frame over 50 ms in those runs. Each can be switched off:
  - A family (a model's LOD set) first seen in flight joins the published GPU scene in place instead of republishing it, which cost about 110 ms of the build thread for 6,350 actors. A publication leaves spare rows for families, parts, batches and role lists; an appended family's rows go past the published ones, so frames in flight never read them, and each slot takes the new part rows at its next latch. New batches start with empty argument ranges that the placement re-cuts. When the families do not fit, or an existing actor moves to a new family, the scene republishes as before (`SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES=0` always republishes). Publication and the append build their rows with one shared emitter.
  - A model's LOD models are parsed on the thread pool as soon as the model loads, as DX11 loads all LOD meshes with the model; the first LOD switch only uploads them. Before, a LOD switch parsed the MWM on the build thread, about 60 ms at the first rock field (`SE_VULKAN_PREFETCH_LODS=0`). The prefetch also builds and compacts the shared world vertex and index streams, so the first use only copies them to native and registers the part ranges: that step's worst frame fell from 33.5 to 4.3 ms, and Vulkan's worst rock-150 frame from 24-30 to 15-17 ms (two more pairs; DX11 9 ms). Skinned models and `SE_VULKAN_NATIVE_MODEL_STREAMS=0` build their streams at upload as before.
  - The CPU detail profiler reports each phase's worst single frame (`PhaseMax` in `flight-phases.json`), and the harness reports the `AppendFamilies` publication cost; it times model parsing and upload (`ModelParse`, `ModelUpload`).
- Model world vertices are built, compacted and uploaded from native memory and freed after upload (native copies them into staging during the call); only skinned models keep a managed copy, for skin parts. SE_VULKAN_NATIVE_MODEL_STREAMS=0 keeps the managed path. Voxel cell part-index copies and part-geometry arrays are pooled until the mesh applies, the apply list is reused, and the GPU scene view array only grows. The 1500 m/s planet leg allocates 0.45 GB against DX11's 0.43 GB, with 30 gen-0 / 20 gen-1 collections against DX11's 33 / 20 and 0.34 s of GC pause against 0.60 s.
- Cut per-frame and per-update allocation that DX11 does not have: render messages no longer allocate the highlight and decal closures; the main frame constants, projections, shadow constant blocks, environment draws, GPU scene views and query results, frame packets and view frustums are reused; particle wrappers are cached per stock object and the particle draw sets its static settings through compiled accessors; voxel cell meshes are queued without closures. The 1500 m/s planet leg now runs 33 gen-0 / 20 gen-1 collections against DX11's 35 / 19, with about 0.37 s of GC pause against DX11's 0.59 s; planet hold allocates 76 MB against DX11's 94 MB.
- Rigid and model instance batches are keyed by world-space cell instead of the cell of their camera-relative origin. A batch's bounds grow from its instances, so the cell only groups them; keyed relative to the camera, every batch re-keyed every few frames in flight and was rebuilt (new batch, instance array, object constants and dictionary entry) until 32,768 stale entries forced a reset (`SE_VULKAN_WORLD_RIGID_CELLS=0` keys by the camera-relative origin). Actor traversal allocation at 1500 m/s 21 → 6 KB a frame; 1500 m/s planet flight 0.66 → 0.59 GB (gen-0 49 → 47, gen-1 26 → 22; DX11 34 and 18). Two paired runs against the previous commit: gen-1 27/27 → 22/22, GC pause 0.55/0.55 → 0.42/0.43 s on the 1500 m/s leg; medians unchanged (2.93/2.89 → 2.94/2.94 ms).
- Particle light updates read and write the stock light and effect through typed compiled accessors instead of reflection, which boxed every float, vector, matrix and the 264-byte light data on each access. Particle allocation 61 → 7 KB a frame (`SE_VULKAN_PARTICLE_TYPED_ACCESS=0` uses reflection). Decal constants are written in place, without a closure and three temporary arrays per decal, and the decal pass no longer copies the decal table each frame. Planet hold allocation 323 → 193 MB per leg (gen-0 33 → 22, gen-1 9 → 3); 1500 m/s planet flight 0.74 → 0.66 GB (gen-0 60 → 49, gen-1 30 → 26; DX11 34 and 18). Two paired runs against the previous commit: gen-1 28/29 → 26/27 and GC pause 0.58/0.63 → 0.53/0.53 s on the 1500 m/s leg; medians unchanged.
- Cut the renderer's steady allocation further. Planet hold allocation 703 → 323 MB per leg (gen-0 collections 85 → 33); 1500 m/s planet flight 1.20 → 0.74 GB (gen-0 107 → 60, gen-1 39 → 30; DX11 0.42 GB, 34 and 18). Two paired runs against the previous commit, before the foliage pool fix: planet hold median 1.88/1.89 → 1.84/1.86 ms, 1500 m/s median unchanged (3.02/3.00 → 3.03/2.97 ms), gen-1 40/42 → 36/34.
  - Sprite packets hold plain values. Each glyph and HUD sprite built five small arrays a frame; arrays are built only for offscreen targets and tests. One-line text is no longer split.
  - The probe configuration passes to native as input only: the plain `ref` marshalled its 7.5 KB frame block and projections back into new arrays on every call. The six probe faces write their frame constants and matrices into reused buffers.
  - Foliage point slots come from a shared pool and return to it once the upload batch copies them (`SE_VULKAN_FOLIAGE_POINT_POOL=0`). The staging pool keeps up to 4 MB per size instead of 16 arrays.
  - The billboard projections and the shadow pass constants reuse their arrays.
- Cut the recorder's growth and the plugin's allocation when flying fast. 1500 m/s planet flight (two paired runs, the three switches off against on): median frame 3.01/3.08 → 2.99/3.02 ms, gen-1 collections 63/63 → 41/43, GC pause 1.05/1.02 → 0.77/0.79 s; planet hold unchanged. Each can be switched off:
  - The recorder's draw sort splits into four quarters sorted on workers and merged, for 2,048 draws or more. The comparator ends in the draw index, so the order is unchanged. Sort lap 0.336 → 0.208 ms (`SE_VULKAN_PARALLEL_SORT=0`).
  - The G-buffer's worker draw lists are built for all four phases in one pass, merging the GPU-resident batches into the already ordered managed entries instead of sorting each phase's whole list (`SE_VULKAN_OLD_MAIN_MERGE=0`; `SE_VULKAN_OLD_MAIN_MERGE_CHECK=1` compares against the per-phase lists and throws on a mismatch).
  - The voxel mesher's vertex and index staging arrays come from a shared pool and return to it once copied to native memory; one new pair per meshed cell was about 1.5 GB per leg (`SE_VULKAN_VOXEL_PROCESSOR_POOL=0`). The mesh repack reuses one index array per thread.
  - The stock particle wrappers' reflection caches no longer allocate a closure per lookup.

  Allocation on that leg fell from 3.15 to 1.21 GB (DX11 0.42 GB); gen-1 collections 76 → 42 (DX11 18).
- The flight harness samples allocations by type and GC collections per leg (`SE_VULKAN_FLIGHT_ALLOC=1`, writes `flight-allocations.json`). Its timing hooks no longer take Harmony's `__originalMethod`, which built a method object on every hooked call (about 160 MB per leg in the Vulkan process only), and its GPU churn hook caches its field lookups.
- Cut the voxel step's growth when flying fast. 1500 m/s planet flight (two paired runs, all three switched off against on): median frame 3.14/3.16 → 3.08/3.08 ms, gen-1 collections 102/93 → 71/64, GC pause 1.34/1.37 → 1.23/1.24 s; planet hold unchanged. Each can be switched off:
  - Foliage draw packets are written straight into one reused buffer in the native layout, from a per-layout constants template with only the matrix rows and dither written per draw, and reach `sevk_queue_foliage` pinned. About 390 draws a frame each built a reflected constant buffer by field name and were marshalled one by one. Voxel draw step 0.63 → 0.36 ms a frame, its allocation 126 → 7.5 KB (`SE_VULKAN_FOLIAGE_RAW_PACKETS=0`).
  - A capturing stage A's deferred voxel mesh batch no longer waits for the previous frame's launch: it replays in its own stage B, after that launch. The no-draw path still waits (`SE_VULKAN_VOXEL_FLUSH_JOIN=1` always waits).
  - Each changed cell's mesh is copied from the game's buffers in the parallel repack instead of serially inside the clipmap update. Workers only read the game's buffers; the owner disposes them (`SE_VULKAN_VOXEL_PREPARE_COPY=0` copies in the update).
- Fixed: voxel cell commits and removals went into one list that stage B copied and cleared while the next stage A could append to it, so a removal landing in between was lost and its native cell leaked. Stage A now seals them into its frame's emission, which only that frame's stage B reads.
- The CPU detail profiler splits voxel emission into records, foliage draws, foliage flush and foliage retirement; the flight harness reports phases down to 5 µs.
- Foliage records with one descriptor update per draw. The shared bindings, including the stage extras uniform and catalog resources, are written once per foliage kind into a template set; each draw copies them and writes only its object constants and color/normal arrays, and the pipeline binds only when the kind changes. Before, each of about 390 draws a frame rewrote every binding one call at a time. 1500 m/s planet flight (two paired runs): foliage recording 0.38 → 0.27 ms a frame, median frame 3.23/3.33 → 3.20/3.18 ms (`SE_VULKAN_FOLIAGE_SET_TEMPLATE=0` writes every binding per draw). Catalog binding hit/miss counters now count once per kind.
- The spectator flight's native timing reports default to the legs `SE_VULKAN_FLIGHT_LEGS` names, and the first leg always resets them, so a single-leg run no longer reports only loading frames.
- Upload batches no longer wait for the previous frame's present before they submit. With present overlap on, the batch submits under the queue lock while that present is still pending; it touches no swapchain image, and the join waited for the previous frame's GPU work on every frame that uploads. 1500 m/s planet flight (two paired runs): median frame 3.38/3.38 → 3.34/3.33 ms, 211/213 → 216/216 fps; planet hold and 500 m/s unchanged (`SE_VULKAN_UPLOAD_PRESENT_JOIN=1` restores the join).
- The recording no longer waits for the previous frame's present before acquiring its swapchain image. Frame N's present waits for N's GPU work, and N+1 used to join it before acquiring, so the GPU idled through the rest of N+1's recording. Now one lock keeps the frame queue's submits and presents and the swapchain's acquires exclusive, N+1 acquires while N's present waits, and the join moves to just before N+1's submit; the swapchain gets a second spare image. Planet hold (three paired runs): median frame 2.73/2.74/2.70 → 2.64/2.64/2.67 ms; rock hold unchanged (`SE_VULKAN_PRESENT_OVERLAP=0` restores the old join; `=2` also submits ahead of the present, opt-in because synchronization validation reports WRITE_AFTER_PRESENT on the swapchain images). Direct present only; decoupled present keeps the join.
- The G-buffer's voxel cell draws record on up to four worker threads, starting once the cascade jobs are queued, so they record while the recording thread does the spot shadows and cascades, as DX11 overlaps passes on deferred contexts. Each worker fills a secondary command buffer that runs in the original draw order. Frames that may write the velocity target record at the G-buffer instead, still split across workers. Planet hold (two paired runs): median frame 1.95 → 1.91 ms; the recording thread's own work fell about 0.15 ms, which now goes to waiting for the previous present (`SE_VULKAN_OLD_MAIN_AHEAD=0` records at the G-buffer, `SE_VULKAN_PARALLEL_OLD_MAIN=0` records on one thread).
- Paged voxel meshes bind their page once and draw at their offsets, so consecutive cells on one page skip the buffer rebind. The recorder's voxel lap fell from about 0.24 to 0.20 ms (`SE_VULKAN_VOXEL_PAGE_DRAWS=0` binds each mesh).
- GPU actor commits reuse an actor's source when its instance bytes are unchanged (per-frame allocation 13.8 → 5.5 KB) and keep an actor whose model has no GPU path on the fallback until its model or binding changes, instead of retrying and throwing about once a frame (`SE_VULKAN_GPU_SOURCE_REUSE=0`, `SE_VULKAN_GPU_FALLBACK_HOLD=0`).
- The resident voxel cull runs as a job that starts once the shadows are fitted, overlapping the actor traversal, instead of inline in the build thread's voxel step. Any cell change waits for a running cull and discards it, and cells kept only for a shadowed spot are held apart until the spot state is known. Planet hold (two paired runs): median frame 2.21/2.18 → 2.03/2.02 ms, voxel step on the build thread 0.49 → 0.20 ms; rock hold unchanged (`SE_VULKAN_VOXEL_RESIDENT_PLAN=0` culls inline).
- Cut the planet hold's steady frame. At the planet the frame was 3.7 ms against DX11's 1.3 ms; it is now 2.1 ms. Each change can be switched off on its own:
  - Voxel cell emission and the recorder's material lookup run on worker lanes. All parts of a cell with the same layout share one constant block instead of one block per part.
  - Shadow-only voxel cells (outside the view and the probes) that no cascade updating this frame contains, with no shadowed spot active, are no longer emitted. They were about 6,600 of the 8,100 voxel draws a frame (`SE_VULKAN_VOXEL_CASCADE_CULL=0` keeps them).
  - Undithered voxel cells draw with a twin of SE's voxel G-buffer pipelines that has early fragment tests (`SE_VULKAN_VOXEL_EARLY_DEPTH=0` turns it off). SE's voxel pixel shaders call `Dither()`, whose `clip()` runs only for a fading cell. The discard still kept every terrain draw on late depth, so all 1.38 M overlapping fragments ran the 9,600-instruction triplanar shader; early depth leaves 0.92 M. Voxels also draw in submission order within a pipeline, and the managed side submits them near to far (`SE_VULKAN_VOXEL_FRONT_TO_BACK=0` sorts them by mesh).
  - Voxel material arrays keep their sources' compressed format (BC7 color and extensions, BC3 normal-gloss) and copy each source's own mips, as DX11's `MyFileArrayTexture` does. They no longer render every layer into RGBA8, so array memory is a quarter of what it was (`SE_VULKAN_VOXEL_COMPRESSED_ARRAYS=0` restores RGBA8).

  Planet hold (same view on both backends, checked by screenshot):

  | | before | after | DX11 |
  |---|---|---|---|
  | median frame | 3.7 ms | 2.1 ms | 1.3 ms |
  | GPU frame | 1.82 ms | 1.46 ms | 1.01 ms |
  | voxel G-buffer (GPU) | 0.70 ms | 0.37 ms | |
  | shadow-only voxel draws | 6,633 | 585 | |

  Resident on/off screenshots in one process, and paired runs for early depth, show no terrain change beyond the scene's flashing light.
- Diagnostics:
  - `SE_VULKAN_GPU_PASS_TIMING` now splits the G-buffer by stock phase. It also reports pipeline statistics for the main geometry: vertex invocations, clipped primitives and fragment invocations.
  - The spectator flight reports DX11's GPU frame per leg (`Reports/dx11-gpu.json`, from SE's own always-on `GPUFrame` timestamps).
  - `SE_VULKAN_FLIGHT_SHOTS=1` takes a screenshot of each hold leg on either backend.
  - `SE_VULKAN_FLIGHT_LEGS` and `SE_VULKAN_FLIGHT_HOLD_SECONDS` select legs and hold length.
  - `SE_VULKAN_RUN_OVERRIDES` (keys without the `SE_VULKAN_` prefix) sets switches over a lane's own.
  - `SE_VULKAN_DEBUG_VOXEL_SCISSOR=1` shades voxel draws into one pixel, to separate pixel cost from per-draw cost.
  - `SE_VULKAN_DEBUG_MOVERS=1` logs which actors and callers mark GPU actors dirty.
- GPU-scene republications cost less. A publication zero-filled each of its about 23 GPU-only buffers with its own submit-and-wait; it now fills them in one submission (`SE_VULKAN_GPU_OPAQUE_BATCH_FILLS=0` restores one each). The registry snapshot behind it uses hashed instead of ordered lookups and reserves its tables. Each publication in the spectator flight averages 124 ms, against 136 ms with the fills unbatched. The GPU-scene CPU costs (`SE_VULKAN_CPU_DETAIL=1`) also report each publication's total, its idle wait and its fill submission; older native libraries keep the 40-value form.
- Voxel mesh batches no longer make the build thread wait for the previous frame's recording. Each frame's batch is a deferred native call: while a recording is in flight it queues and applies in order once the recording ends. Native keeps the upload and removal lists but not the vertex memory, so geometry disposed before its batch applies is held until native reports that batch done. A stage-B cell commit that needs a mesh still queued waits for the recording at that point (10 times, 15 ms in all, in the 1500 m/s leg). In that leg, voxel update time on the build thread fell from 2.73 to 1.86 s, frames over 50 ms from 10 to 6 and their time from 0.97 to 0.67 s. `SE_VULKAN_VOXEL_DEFERRED_MESHES=0` restores the plain call; native libraries without `sevk_apply_voxel_meshes_deferred` fall back to it. Vulkan only.
- Resident voxel cells now register their recipes in stage B. A cell commit carries each part's recipe definition, and the native commit keeps the cell's recipe when the part is unchanged or registers a new one. Stage A no longer makes a registration call that waited for the previous frame's recording. Registration can overlap a released recording, so it shares a lock with the recorder's one recipe write (revalidation). In the 1500 m/s planet leg, frames over 50 ms fell from 23 to 8 (1.75 → 0.80 s) and the 99th-percentile frame from 50 to 36 ms. `SE_VULKAN_VOXEL_DEFINED_COMMITS=0` restores managed registration; native libraries without `sevk_voxel_cells_queue_defined` fall back to it. Vulkan only, like the rest of the resident voxel path.
- Cut the slow frames when voxel clipmaps stream in bursts at 1500 m/s. Each world recipe sat in about nine hash sets, one per resource it uses (mesh, pipeline, voxel material group, arrays), and voxel streaming adds and drops about 240,000 recipes in a 20 s leg. Each set is now a plain list in which every recipe keeps its own slot, so adding and removing are O(1) and never hash. Batched recipe registration also validates each recipe once instead of twice.

  In the 1500 m/s planet leg:

  | | before | after |
  |---|---|---|
  | recipe publication | 475 ms | 146 ms |
  | recipe invalidation on mesh removal | 354 ms | 142 ms |
  | frames over 50 ms | 37 | 23 |
  | time in those frames | 2.76 s | 1.72 s (DX11: 6.5 s) |
  | 99th-percentile frame | 60 ms | 49 ms |
- The spectator flight's `VoxelCells` counters now also report native voxel mesh batches and recipe registrations by step.
- Cut the voxel grass cost when flying fast over planets. Every new or retired grass stream was its own native call, and each one waited for the frame being recorded and the cell-emission job, then created three GPU buffers. At 1500 m/s that cost 2.8 ms per frame. A frame's grass uploads and removals now go out in one deferred call, which stage B replays, using the shared geometry pages and staging. Set `SE_VULKAN_FOLIAGE_BATCH=0` to send one call per stream.

  In the 1500 m/s planet leg:

  | | before | after |
  |---|---|---|
  | grass upload per frame | 2.8 ms | under 0.05 ms |
  | frame | 12.4 ms | 9.5 ms |
  | median frame | 9.7 ms | 6.6 ms |
  | fps | 81 | 105 |
- Register the draw recipes of newly committed voxel cells in one native call per frame (`sevk_register_world_recipes`) instead of one call per part.
- CPU detail adds voxel timers: `VoxelFoliagePrepare`, `VoxelFoliageUpload`, `VoxelCommit`, `VoxelCommitMaterials` and `VoxelCommitRecipes`.
- Keep voxel cells resident in the native renderer. Each frame used to send one packet and one object-constants block for every material part of every visible voxel cell: about 8,800 for a planet view. Native now keeps each cell's parts and writes their constants itself. Each frame, the plugin sends one record per drawn cell (transform, LOD, dither, spherize, shadow cascades), and the cell-emission job turns these records into draws. A cell is recommitted only when its meshes or material groups change. Culling, shadow cascades, foliage and visibility stay in the plugin.

  Results in the spectator flight 150 m above Pertam:

  | | before | after |
  |---|---|---|
  | planet hold, frame | 5.5 ms | 3.8 ms |
  | planet hold, fps | 180 | 262 |
  | planet at 500 m/s, frame | 7.4 ms | 5.3 ms |
  | planet at 1500 m/s, frame | 15.4 ms | 11.9 ms |

  In a same-process off/on/off capture, resident cells changed the image less than the off/off control did. The only differences were in the sky.

  This is Vulkan only, because the stock DX11 renderer draws voxels itself. Set `SE_VULKAN_VOXEL_RESIDENT=0` to send per-part packets again.
- The spectator flight reports resident voxel counters per leg (`VoxelCells`: native draws, stale parts, managed parts, commits). With `SE_VULKAN_FLIGHT_RESIDENT_AB=1`, it turns resident cells off, on and off during the planet hold and saves a screenshot in each phase (`Reports/ResidentAB`).
- Fix Rich HUD windows (such as Anomaly's F2 terminal) and other screen-anchored HUD shaking while motion interpolation is on. The game places these billboards a few centimetres in front of its camera for each update, but Vulkan drew them from the interpolated camera. LDR/PostPP billboards within 2 m of the game camera now follow the drawn camera, as they do on DX11.
- Reduce stutter when flying fast near planets and asteroids. Each removed voxel mesh scanned every world draw recipe (about 118 µs per removal with 10,000–15,000 recipes); recipes are now indexed by mesh (under 1 µs). In a scripted 1500 m/s flight 150 m above Pertam, the worst frame fell from 2.3 s to 0.84 s. Per-part mesh uploads still make this flight much slower than DX11.
- Make voxel cell streaming cheaper. Each clipmap update now sends its cell geometry to the renderer in one call, and voxel parts suballocate shared vertex/index pages instead of creating two GPU buffers each. Native time per streamed cell fell from about 0.8 ms to 0.14 ms in the 1500 m/s planet flight, and the worst frame at 500 m/s from about 0.4–0.5 s to 0.2 s. `SE_VULKAN_VOXEL_BATCH=0` and `SE_VULKAN_VOXEL_ARENA=0` restore the previous paths.
- Cut the remaining stutter when flying fast low over planets. Each environment item (trees, bushes) streaming in or out made the GPU-resident scene republish its whole actor table, about 95 ms each time. Vulkan now adds and removes these actors in place: removed actors leave an invisible slot, new actors of an already-published model take a spare slot and append their instance data, and actors of a model not yet published wait up to 8 frames (drawn through the CPU path meanwhile), so each window costs at most one republish. In paired 1500 m/s planet runs, republishes per leg fell from 74 to 15 and the median frame from 148 ms to 14 ms; the 500 m/s leg's 99th-percentile frame fell from 115 ms to 48 ms. Asteroid and hold legs are unchanged. This is Vulkan-only, because DX11 has no GPU-resident scene. `SE_VULKAN_GPU_OPAQUE_IN_PLACE=0` restores full republishing, `SE_VULKAN_GPU_OPAQUE_REGISTER_FRAMES` sets the registration window, and `SE_VULKAN_GPU_OPAQUE_SPARE_SLOTS` sets the spare count (default a quarter of the actors, at least 64).
- Cut the voxel clipmap stall when flying at 1500 m/s over planets, where 1,000–2,000 cells stream in and out per update. Three fixes:
  - Removing a voxel mesh no longer scans every registered entity model; models now index the meshes they use.
  - Freeing retired meshes no longer erases them one at a time from a long list (one cleanup took about 0.5 s).
  - Cells with several materials split into per-material parts in parallel across the batch, using array remaps instead of dictionaries.

  In the 1500 m/s planet leg, native voxel time fell from 2.9 s to 1.25 s while handling 25% more cells, and clipmap time from 6.9 to 3.0 ms per frame. Over the same 20 s the leg drew 1,108 frames instead of 549, its 99th-percentile frame fell from 403 to 153 ms, and its worst frame from 961 to 277 ms. `SE_VULKAN_VOXEL_PARALLEL_REPACK=0` keeps the split on the calling thread.
- Cut most GPU-scene republications during fast planet flight. Each one stalled a frame by about 135 ms. Two causes are fixed:
  - **Batch range overflow.** When an in-place addition overflows its pipeline batch's draw range, the existing argument arena is now re-cut (about 1 ms, after the same idle wait as a binding patch) instead of republishing. Set `SE_VULKAN_GPU_OPAQUE_RANGE_REPARTITION=0` to republish instead.
  - **Returning families.** Families of earlier publications now stay published while registered, even with no actors at the moment. A streamed tree or bush model whose sector has left no longer counts as a new family when it returns. Retained families are dropped if their geometry changed, if they are superseded by a binding patch, or if they would exceed the texture budget. Set `SE_VULKAN_GPU_OPAQUE_RETAIN_FAMILIES=0` to publish only families that have actors.

  In the 1500 m/s planet leg, publications fell from 16 to 3 and frames over 100 ms from 19 to 4 (DX11: 16). Time in frames over 50 ms fell from 5.3 s to 2.9 s (DX11: 6.5 s).
- Spread voxel foliage generation over frames during fast flight. At 1500 m/s, hundreds of voxel parts entered foliage range in a single frame, and generating and uploading their grass took 60–90 ms. Each emitted frame now spends at most 2 ms on foliage (`SE_VULKAN_FOLIAGE_BUDGET_MS`, 0 for no limit), nearest parts first, with their points generated in parallel (`SE_VULKAN_FOLIAGE_PARALLEL=0` to disable). Grass fills in over a few frames at extreme speed. In the 1500 m/s planet leg, the worst foliage frame fell from 84 ms to 13 ms and frames over 100 ms from 47 to 16–19.
- The CPU-detail GPU-scene costs now count why an in-place membership change fell back to a full publication (`PlaceNoSlots`, `PlaceNewFamily`, `PlaceNoSourceRows`, `PlaceCapacity`, `PlaceRanges`), and the spectator flight reports them per leg.
- Halve the garbage-collection pauses that voxel streaming causes during fast planet flight. Each voxel part kept its CPU-side geometry (which foliage reads later) as managed arrays for as long as the cell lived, so every streamed cell's geometry was promoted out of the youngest GC generation. Part geometry now lives in native memory, is freed when the part retires, and is uploaded without pinning. In the 1500 m/s planet leg, gen-1 collections fell from 250 to 84, gen-2 from 3 to 0, and GC pause from 1.9 s to 1.2 s, against about 0.45 s per leg with no voxel streaming. The worst frame fell from 302 to 250 ms; the 99th percentile is about the same, so the remaining slow frames have another cause.
- The scene performance harness gains a spectator flight lane (`SE_VULKAN_SPECTATOR_FLIGHT=1`): a scripted pass by the nearest asteroid and low over the nearest planet, logging each presented frame with its voxel work, native upload/removal time and GC counts. With `SE_VULKAN_CPU_DETAIL=1` it also writes `flight-phases.json`: per-leg renderer phases, the slowest frames, GPU-scene publication counts and costs, and which models were added and removed.

## 1.11.1 — 2026-12-12

Fixes from [PR 1](https://github.com/PhoenixTheSage/SE-Vulkan/pull/1) by viktor-ferenczi.

- Stop offering the same restart every time after Vulkan falls back to DX11. Display now opens on DX11; **OK** saves DX11 without a prompt and **Cancel** keeps the saved choice. The status screen and log report a restart only for a pending switch, including an acknowledged recovery retry.
- Selecting Vulkan in Display when it cannot start this session shows the reason instead of saving it. A plugin conflict names the DX11-only plugins and asks for a restart after changing the Pulsar profile. Crash recovery still allows an explicit retry.
- With Vulkan active and DX11 recovery scheduled, confirming a resolution change keeps both the Vulkan preference and the scheduled recovery.
- Log the fallback reason at plugin start.

## 1.11.0 — 2026-12-12

Fixes from the PluginHub review of PR 489.

- Ship no shaders compiled from the game. The release archives now carry only the stock catalog's manifests (variant recipes and hashes). On the first Vulkan launch the plugin compiles the 2,684 modules from the installed game with the bundled DXC and accepts each one only if its SPIR-V hash matches the release. The catalog goes under `Storage/Vulkan/ShaderCatalog` in the game's user data. This takes about two minutes once and overlaps game loading.
- The release archives are built by GitHub Actions (`release-assets.yml`): the native libraries, DXC and the SPIRV-Tools validator from pinned sources, plus the media runtime from the same run's `media.yml` build. Each archive has a build provenance attestation.
- Move the object-motion, indexed-motion and GPU stock shader compile caches from the shared temp folder to `Storage/Vulkan/PipelineCache/Shaders` in user data.
- Stop shipping media build logs, and redact the builder's profile path from the shipped configure headers. Media runtime files are now exempt from line-ending conversion, so their committed bytes match their manifests.
- Name the copyright holder in `LICENSE`.
- Leave Pulsar's `-lazyPreload` flag alone instead of turning it off for every preloader plugin. When Pulsar reuses its cached patched game assembly without calling `Preloader.Patch`, the factory call itself shows the patch is present; an unpatched cache keeps DX11.
- Ship the committed bytes of the plugin's HLSL sources and catalog manifests: `Assets/Shaders/**` is exempt from line-ending conversion.

## 1.10.0 — 2026-12-12

- Accept a plugin's `VRage.Render11`/SharpDX references when its assembly declares `[assembly: SEVulkan.DualRenderer]` (its own `SEVulkan.DualRendererAttribute`, matched by full name). This replaces the RendererRoute handshake check, so dual-renderer plugins can ship DX11 code in the one assembly Pulsar compiles.
- Test harnesses find Anomaly's DX11 framework and the frame-generation and Reflex DX11 types in the main assemblies.
- Align the source (PluginHub) assembly version with the release version.

## 1.9.2 — 2026-12-10

Fixes found by installing 1.9.1 the way PluginHub does.

- Stage DXC inputs in a short per-user temp folder (`%TEMP%\sevk\<hash>`) on Windows instead of inside the shader cache. DXC cannot open include paths of 258 characters or more and reports them as "file not found", so a deep user-data folder (a long `-appdata` path or user name) stopped startup at the HBAO shaders. A staged path that would still be too long now fails with a clear message. Linux keeps staging inside the cache.
- Do not crash when the game window goes away while the renderer is resizing its swapchain. A lost surface now suspends output like a minimized window; before, closing the game could end in a crash report ("query surface capabilities failed").
- Windows startup harness: `Run-HubInstall.ps1` installs the plugin through Pulsar from a PluginHub manifest (GitHub source build plus the release asset zip) and runs the startup smoke against it.

## 1.9.1 — 2026-12-10

PluginHub readiness and the Linux build.

- Fix the Linux native build. Clang rejected the Reflex session's `host_call` because it was called before its deduced return type was defined (MSVC accepted it), so `libse_vulkan_native.so` had not built since 1.7.0. The return type is now explicit.
- Package the runtime assets for PluginHub with `scripts/package-assets.py`: the native library, SPIR-V, stock shader catalog, DXC/SPIRV-Tools and media runtime. It writes one byte-reproducible zip per platform plus `release-manifest.json`, and refuses a native library missing any declared export. Pulsar downloads the zip for the running platform from the `assets-<version>` GitHub release, checks its SHA-256 and extracts it beside `plugin.dll`. See README "PluginHub release assets".
- Report the real version in Pulsar source builds: the hard-coded assembly version was still 1.7.0.
- Use a GUID-based Harmony id for runtime patches instead of the bare `Vulkan`, so it cannot collide with another plugin.
- `Vulkan.xml`: declare assets with `<Asset Name="AssetFolder" …/>`, because Pulsar ignores a bare `<AssetFolder>` element. Drop the Lib.Harmony and Mono.Cecil NuGet references, since Pulsar ships and references both.

## 1.9.0 — 2026-12-10

- Cache whether any GPU-opaque part needs distance fade when parts are published, instead of scanning every part each frame while recording (about 0.37 ms of recording per frame).
- Cheaper GPU-scene commits for moving grids (about 370 actor pose updates a frame on Pertam): reuse the update buffers instead of allocating about 0.7 MB a frame, cache each model's GPU technique support, keep validated appearance tables without copying or re-checking them in the native registry, and move rather than copy queued resident actors. The frame-build stage fell from about 4.25 to 4.03 ms.
- Root-relative GPU poses for moving grids (`SE_VULKAN_GPU_ROOT_POSES=0` turns them off). A block actor's pose is committed once relative to its grid root; when the grid moves, the plugin sends one root pose and the native registry recomposes the blocks the way the game does. On Pertam this replaces about 345 of the 370 per-frame pose commits with about 3 root poses, and the frame-build commit step fell from 0.80 to about 0.5 ms. `SE_VULKAN_GPU_ROOT_POSES_VERIFY=1` compares each composed pose with the game's world matrix (2.7 million checks, maximum difference 0).
- Build the GPU-opaque recording batch lists in a pool job started when stage B latches the frame, joined when the recording applies it, instead of on the recording thread (about 0.31 ms a frame; `SE_VULKAN_GPU_OPAQUE_LATCH_MEMBERSHIP=0` turns it off, `SE_VULKAN_GPU_OPAQUE_LATCH_VERIFY=1` checks the lists against an uncached rebuild). Pertam frame interval with it: 4.01–4.13 ms with and without Anomaly idle, against 4.18–4.42 ms in paired runs without it.
- Pertam, paired against 1.8.1 (plugin and native): frame interval 4.23–4.28 ms against 4.64–4.69 ms without Anomaly, and 4.22–4.31 ms against 4.73–4.77 ms with Anomaly idle.

## 1.8.1 — 2026-12-10

- Turn decoupled present off by default. With driver 621.01 its worker's present call blocked for about 15 ms, and the render thread waited on it. In the Pertam orbit lane, frame cadence improved from 15.8 ms to 6.3-6.4 ms and the present call from 15.1 ms to 0.36 ms. `SE_VULKAN_DECOUPLED_PRESENT=1` turns it back on.
- Keep the GPU-driven opaque cull's spot-signature buffer in VRAM. It was in the host-visible BAR heap, which Windows moves to system memory when Resizable BAR is off; that made the cull 14 times slower (2.5 ms instead of 0.37 ms). In the Pertam orbit lane the render thread now takes about 2.6 ms, with a 4.6 ms cadence, with and without Anomaly idle.

## 1.8.0 — 2026-12-09

SE 1.211.019 compatibility, smoother frame pacing and faster startup.

- Add a Vulkan render-thread frame-rate waiter and a SmoothFrames settings screen; sample committed simulation poses one tick behind through a render-only pose history.
- Warm the shader catalog and Windows performance-counter caches during Pulsar's patch pass to shorten startup, with shader startup progress reporting.
- Honor Anomaly consumer demand for owned products and add product-demand GPU and harness regressions.
- Add VS Code tasks to rebuild all SE plugins.

- Rebind the vanilla shader catalog to the 1.211.019 `VRage.Render11.dll`. All 217 shader sources and the renderer's permutation inputs are unchanged from 1.210.014, so the 20,736-variant catalog and its supplements stay valid; the previous archive is kept as `catalog.xml.gz.se1210014.bak`.
- Handle the three new render messages: `UpdateGeneratedTexture` rewrites a live generated texture as stock does, while `Dx12FeatureMenu` and `SetCullObjectBody` are baseline no-ops (DX11 ignores them). Message catalog, coverage script and `RenderMessages.json` now list 150 kinds.
- Follow the camera for billboards parented to `MyBillboard.PARENT_ID_CAMERA`, matching stock `MyBillboardRenderer.TryGetParentMatrix`; these were previously dropped as having no parent actor.
- Apply `SetInstanceBuffer` local AABBs only when they are valid, matching the 1.211 stock handler.
- Give skinned characters bone motion vectors through Anomaly GBuffer velocity owners, matching DX11: each skinned draw binds last frame's bone palette (t16) so limbs and held tools no longer ghost under temporal upscalers.
- Cover skinned characters in the native object-motion replay used without an Anomaly velocity owner (native FSR, DLSS, frame generation). They previously had no motion vectors there at all; the replay now re-skins them with this frame's and last frame's bone palettes.

## 1.7.0 — 2026-11-03

- Add shared Advanced settings for startup scheduling and GPU scene options. Default optimized paths on, preserve environment overrides and show pending restart notices.
- Add Vulkan Reflex sleep, markers, frame identity and timing through Anomaly, including generated outputs, asynchronous submission and swapchain recreation.
- Reuse native recording state, fuse GPU view and shadow work, parallelize stock recording and improve visibility and motion handling while preserving fallback and ownership evidence.
- Recover from asynchronous submission failures and synchronize generated output acquisition. Support storage-capable SDR swapchain images for the Windows Steam overlay while rendering through sRGB views.
- Expand critical path profiling and add focused GPU, configuration, Reflex lifecycle and live harness coverage.

## 1.6.0 — 2026-11-01

- Add opt-in frame building and two-stage build/launch pipelines with latched actor, light, environment, voxel and postprocess state, rotating snapshots, native frame gates and thread-placement controls.
- Add GPU-driven opaque ownership under the staged pipeline, parallel recording preparation, retained stock bindings and consecutive indirect draw runs; retain explicit CPU fallback and admission checks.
- Protect queued GPU scene inputs during topology publication and scene clearing, and consume them for both synchronous and worker recording. Add missed-frame, discarded-publication and overwritten-latch diagnostics.
- Stop retained conditional spotlight groups from scattering into unallocated reference spans; add deterministic staged-publication, scene-clear, pixel and reference-canary regressions.
- Add a shared native job pool and ordered parallel emission; reduce actor traversal, texture lookup, packet allocation and recording work through stable main order, resident reads, caches and incremental bounds.
- Overlap publication with native recording, decouple presentation, add opt-in async submission, enable GPU light tiles and early cell/parallel recipe paths, and scissor spotlight passes. Preserve low-latency presentation and guest compute light-tile barriers.
- Repair present-copy synchronization, OUT_OF_DATE recovery, world-unload highlight draws and texture-handle lifetime after texture destruction or unload.
- Restore celestial view/probe scale and twinkle clock inputs for Anomaly packs.
- Extend the performance harness with fullscreen, uncapped, frame census and burst-capture controls; record profiling, image comparisons and remaining acceptance limits in the validation and planning docs.

- Replace the sticky startup-recovery latch: unclean exits are attributed to the renderer or the game, the main menu prompts after the second counted exit, DX11 fallback happens only for renderer-attributed crashes, and driver/plugin changes release a fallback automatically.
- Fix the crash when SE-FRS turns FSR on: FidelityFX now gets a device-proc resolver that maps KHR aliases (`vkGetBufferMemoryRequirements2KHR`) to their core 1.4 entry points and stubs the debug-utils and AMD marker calls the device never enables. `ffxQuery`/`ffxDispatch` now get the context's address, the create descriptor no longer pads before `maxRenderSize` (FFX was building zero-width resources), and depth is passed as a sampled color image rather than a depth target.
- FSR upscales the AfterTonemap image at the same point as DLSS (LDR tonemap output, or the graded FP16 image under an HDR display tenant) instead of pre-tonemap `world.hdr`, which composed untonemapped and dark. The HDR create flag follows the input, matching DX11 SE-FRS.
- Bias the world material sampler by `log2(render/display)` while DLSS or FSR renders below native, so upscaled frames keep display-resolution texture detail (fine grates no longer blur away in Balanced/Performance).

## 1.5.0 — 2026-10-24

- Add voxel geometry owners and align glass reserved inputs with DX11.
- Add native temporal jitter ownership, FSR reactive input, projection-derived FSR FOV and DLSS sharpness configuration.
- Publish tonemap inputs, grading values and the render clock; grade HDR display tenants into FP16 at the tone position.
- Replay DebugDrawLine3D and expose display state, live tearing/latency controls and HDR screenshots.
- Produce RayScene v1 frames and add a native tenant compute session with software tracing lanes, BLAS/TLAS acceleration structures and inline ray query.
- Measure tenant lists with GPU timestamps and expose completed measurements to adaptive budgets.
- Update portable ray ownership, upscaler and scene-submission fixtures; clean up late color-history fixtures after execution.

## 1.4.0 — 2026-10-23

- Include the unpublished 1.3.0 pipelined native recording and native OLD grid-cell work in this branch history.
- Capture authenticated immutable shader sources and activate transactional native owner generations for raster/postprocess, lighting, atmosphere/foliage, decals, probes, particles, shadows, geometry, OIT, glass/holo and billboards.
- Execute reserved catalog resources, binding extras, null/format semantics and fenced resource/history lifetimes; emit same-invocation velocity and attachments from admitted classic/native-cell/GPU owners.
- Pack native publications asynchronously after ordered parallel selection, defer OLD cell emission with reader/mutation joins, and reduce voxel/material/group-owner publication overhead.
- Expose async policy controls, wait-site diagnostics, strict stage interfaces, celestial probe rendering and the GBuffer velocity developer probe; preserve stock capabilities when extension interfaces fail closed.
- Expand native contract tests, production GPU owner/probe/feedback regressions, performance harness controls and next-session planning documentation.

## 1.3.0 — 2026-10-21

- Pipeline native recording: frame N records on a native worker while managed frame N+1 runs. Native calls keep their serial order (30 void calls queue with copied arguments, seven GPU-result reads answer from a launch snapshot with a verified cascade-cache prediction, every other call waits and replays the queue). Private Pertam present cadence measured 13.28 → 10.59 ms in paired runs. `SE_VULKAN_PIPELINED_RECORDING=0` restores serial recording.
- Add a native producer for static OLD cube grid cells: managed code commits cell inputs and per-LOD retained parts on change (pose-only commits for moving grids), and native code reproduces the retained-submission decision and appends the same world draws. `SE_VULKAN_NATIVE_CELLS=0` opts out.
- Order equal stock OLD sort keys by logical draw owner, then submission, instead of spatial-query order; add a submission tie-break to the final world sort branch. `SE_VULKAN_OLD_OWNER_ORDER=0` restores the previous order.
- Match GeometryStage2 forward (environment probe) parts: managed NEW-pipeline actors no longer draw non-MESH parts into probes, as stock `MyForwardRenderPass` keeps only MESH parts. Enable NativeMixedOpaque by default after the fix (`SE_VULKAN_NATIVE_MIXED_OPAQUE=0` opts out).
- Speed up native pass publication with hashed batch, retained-batch and spot-signature maps, plain keys for unhidden batches and in-place retained-row comparison; publication output is byte-identical by signature.
- Harness: frame cadence (`PresentMs`) alongside render-thread time, telemetry sampled before an asynchronous launch, per-phase native cell ownership in frozen-light lanes, and `-NativeCells`/`-PipelinedRecording` switches. Product-default lanes add `-NativeCells -NativeMixedOpaque -PipelinedRecording`.

## 1.2.2 — 2026-10-21

- Enable native pass scenes, group occlusion and shared stock depth geometry by default when prerequisite policies permit; retain managed fallback and strict checks for an explicitly forced native path.
- Parallelize native pass preparation, managed candidate planning, spotlight secondary-command recording and independent upload copies while preserving publication/submission order and joining before flush or consumption.
- Reject spotlight caster spheres wholly before the stock 0.5 m near plane in both managed and native paths; retain crossing casters and extend bounds regressions.
- Cache group identity resolution and eligibility work, add candidate-planning CPU profiling, and refine frozen-light OFF/ON/OFF reconciliation and isolated policy switches.
- Document retained-path comparisons and serial/parallel parity evidence. Historical private Pertam runs measured roughly 15-17 ms versus 21-22 ms before this step; host noise, remaining CPU costs, deferred paths and the gap to DX11 remain explicit.

## 1.2.1 — 2026-10-20

- Keep CPU mirrors of uploaded frame/projection/object/instance data and use them for motion, attachment and spotlight dependency reads instead of reading uncached GPU mappings.
- Cache material identity by revision and main-group keys by model/fade inputs; use structural keys with precomputed hashes and avoid repeated sorting/path construction.
- Skip redundant dynamic raster-state commands, sort compact copies of the same draw-order inputs, reuse conservative light-tile lists and access large world packets in place.
- Cache indirect skybox path selection and add CPU profiling phases for owner declaration, view selection, setup and prepared appends.
- Support both LinuxCompat window-mode callback signatures, convert millihertz to hertz for the newer callback and reject unsupported signatures; extend bootstrap regressions and cover stable probe-path caching across file appearance and fresh-cache creation.
- Document paired CPU-regression benchmarks and parity checkpoints. The archived private scene improved from about 119 ms mean in 1.2.0 to about 22 ms with these changes; this is workload-specific historical evidence, not a universal performance guarantee. The sub-4.17 ms target remains open; the general lighting/material milestone and deferred parity gates retain the scope documented in LightingParity.md.

## 1.2.0 — 2026-10-20

Heavy DX11 visual parity is in place, but lower performance than previous builds is expected until further optimization passes. Full scene/material parity acceptance remains open; scoped fixture matches do not establish complete renderer equivalence.

- Correct stock material texture color spaces, neutral normal/gloss fallbacks, authored mesh precision, LCD alpha/material inputs, cube LOD filtering and sampler roles.
- Align directional/local lighting, independent light budgets, spatial selection and tile capacity, spotlight projection/cookies/cache behavior, HBAO jitter/borders, HDR targets, bloom and postprocess inputs with stock contracts.
- Recover stock environment-probe mip/precision, sky/indirect sources, staged publication, timed cadence, filtering retention and blend behavior; remove the camera-motion restart that discarded completed work.
- Preserve OLD/NEW opaque and glass material/resource identities, ordering, LOD, ownership and retained actor lifetime across native/grouped/resident submission; extend indexed auxiliary attachments, shadows and motion.
- Implement blended mesh-decal rendering and stock transparent/glass routes, independent settings, depth/culling/OIT order and published material controls.
- Repair flare query coverage/normalization, rotated geometry, cadence and solar ownership, plus additive-top billboard depth behavior.
- Expand generated stock world variants, shader metadata/adapters, native ABI helpers and native policy tests; add material/light/identity, GPU submission/probe/postprocess and matched DX11/Vulkan fixture coverage.
- Document detailed parity checkpoints, corrected quality-pinning comparisons, remaining appearance/order/lifecycle gates and optimization work.

## 1.1.0 — 2026-10-17

- Extend ABI-1 guest capabilities with feature-gated compute/geometry packets, atomic batches, extended constants/resources, mip generation, occupancy, copied point-shadow geometry and independent scene-depth views.
- Integrate shared Anomaly volume prerequisites, current catalog-write validity, before/after phases, safe image replacement, context recovery and render-size/attachment alias handling.
- Replace duplicate hardware-ray HDR lighting with conservative sun visibility in stock material lighting; repair reflected rigid transforms, instance rotation, camera/sun reconstruction, scratch synchronization/alignment, descriptors and BLAS cleanup.
- Preserve scene depth during celestial guest draws and synchronize guest attachment loads, sampled layouts, fresh image clears, HDR snapshots and NGX transfer clears; release NGX parameter maps before shutdown.
- Resolve vendor-upscaler render dimensions before frame/light/postprocess constants and correct stock SSAO coordinate scaling.
- Preserve triangle billboard snapshots, atlas UVs, normals, near-plane depth clamp and LDR/PostPP submission order; draw PostPP on the final output after temporal reconstruction and on generated presents.
- Decode legacy paletted DDS mip chains for GUI textures and render stock Shift-F11 statistics with Vulkan GPU timing plus a developer renderer page.
- Expand native policy/smoke and managed packet/GPU regressions, isolated topology/parity/camera harnesses, architecture and validation documentation.

## Changes included in 1.1.0 (implementation notes)

- Draw PostPP billboards on the final presentation image after temporal reconstruction, fixing the invisible Rich HUD terminal with DLAA/DLSS. Preserve output-resolution depth testing and soft-particle sampling, and replay the overlay on generated presents. Reproduced the missing terminal with 164 queued triangles and NGX evaluating; the corrected in-world capture shows the terminal. The pre-existing NGX shutdown access violation remains separate.
- Match Keen's unclipped billboard rasterization with queried/enabled Vulkan depth clamp, preventing Rich HUD's near-plane triangles from disappearing with small camera/float differences. Preserve LDR/PostPP submission order so backgrounds cannot cover later text or cursor layers. GPU near-plane and production transient-billboard regressions pass on RTX 5070 Ti with validation enabled; live F2 verification remains separate.
- Decode legacy P8 DDS palettes before GUI alpha preprocessing, restoring the main-menu Keen logo on Vulkan. Cover the installed asset's full mip chain, sprite packet and GPU pixels with regressions.
- Preserve Rich HUD triangle billboard snapshots, final atlas UVs and normals on Vulkan, and degenerate the unused quad triangle like Keen's renderer. Add focused billboard packet regressions; live F2 menu verification remains pending.
- Resolve DLSS/FSR render dimensions before building frame, light-tile and postprocess constants, fixing displaced lighting/color when temporal upscaling runs below DLAA resolution. Keep stock SSAO coordinate scaling at unity for exact-sized Vulkan targets. Add native mode/rounding and managed frame-constant regressions; live game visual verification remains separate.
- Replace the hardware ray bridge's duplicate HDR light addition with conservative sun visibility consumed by stock material lighting. Correct reflected rigid transforms, instance rotations, camera reconstruction, sun direction, scratch reuse/alignment, frame-owned descriptors and BLAS cleanup. Add real hardware shadow, rotation and budget-fallback regressions.
- Preserve scene depth across Anomaly celestial guest draws, disable depth writes for their read-only attachment, match the sampled-depth layout, and synchronize guest attachment loads. Add a hardware regression that compares downstream depth bits and checks core/synchronization validation.
- Synchronize transfer clears performed by NGX/DLSS evaluation and release NGX parameter maps before shutting down its device instance.
- Draw the base game's Shift-F11 timing HUD through Vulkan, retaining stock CPU/simulation/network collectors and using Vulkan GPU timestamps in place of DX11 GPU-load statistics. Add a Vulkan renderer page to developer-mode cycling. Live game verification remains pending.

## 1.0.1 — 2026-10-14

- Register an independently retried renderer-neutral Status page through the shared Anomaly terminal.
- Expose Show Status, Show Profiler, and Write report to log from that diagnostic page.

## 1.0.0 — previous release

Release SE-Vulkan 1.0.0 native Vulkan renderer

Version: 1.0.0 (first published release).

Changelog:
- Add a native Vulkan 1.4 renderer for Space Engineers 1.210.014. Windows covers Pulsar Legacy/net48 and Interim/net10. Native Linux uses Interim/net10.
- Select the renderer from Display, keep DX11 as the default, and recover to DX11 when assets, hooks, or incompatible plugins fail closed. A failed Vulkan launch can retry on the next start.
- Render stock materials and depth, lighting, skinning, and instancing, then asteroid clipmaps, planets, atmosphere, grass, transparency, weighted OIT, billboards, and GPU particles.
- Add probes, cascaded and spotlight shadows, SSAO/HBAO, exposure, bloom, tone mapping, FXAA, and dynamic resolution.
- Bundle libmpv and FFmpeg for stock intro and menu playback.
- Replay Anomaly guest fullscreen packets and catalog images, and expose display services for DLSS, FSR, frame generation, HDR, and hardware ray queries.
- Full visual parity, broad gameplay acceptance, and live Linux game verification remain pending.

Co-authored-by: Cursor <cursoragent@cursor.com>
