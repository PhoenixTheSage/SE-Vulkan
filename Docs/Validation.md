# Local validation evidence

## Planet-hold steady frame against DX11 — 2026-12-14

Voxel step cuts (2026-12-16; all three on against `FOLIAGE_RAW_PACKETS=0;VOXEL_FLUSH_JOIN=1;VOXEL_PREPARE_COPY=0`, two interleaved pairs):

| | on (default) | off |
|---|---|---|
| planet-1500 median | 3.08 / 3.08 ms | 3.14 / 3.16 ms |
| planet-1500 gen-1 collections | 71 / 64 | 102 / 93 |
| planet-1500 GC pause | 1.23 / 1.24 s | 1.34 / 1.37 s |
| planet-hold median | 1.90 / 1.87 ms | 1.92 / 1.89 ms |

CPU detail, planet-1500: voxel draw step 0.633 → 0.355 ms, emission 0.436 → 0.168 ms, foliage draws 0.257 → 0.040 ms, foliage flush 0.161 → 0.073 ms, allocation 126 → 7.5 KB a frame. Synchronization-validated planet run: only the 16 known load-time voxel-array messages. Environment 63/63 (raw foliage packets match the marshalled packets byte for byte and draw the same pixels), Voxel 96, WorldPass 551, CTest 28/28. A clipmap update moved to a worker during the actor traversal was measured slower (planet-1500 3.43/3.34 vs 3.21/3.14 ms) and dropped.

Foliage template descriptor sets (2026-12-16; `SE_VULKAN_FOLIAGE_SET_TEMPLATE`, two interleaved pairs, recorder laps on planet-1500):

| | template (default) | per draw (`=0`) |
|---|---|---|
| foliage lap per frame | 0.265 / 0.270 ms | 0.374 / 0.386 ms |
| recording-thread total | 2.59 / 2.56 ms | 2.68 / 2.73 ms |
| planet-1500 median | 3.20 / 3.18 ms | 3.23 / 3.33 ms |
| planet-hold median | 1.88 / 1.89 ms | 1.84 / 1.87 ms (no foliage; noise) |
| foliage draws per frame | 389 / 392 | 383 / 396 |

Environment GPU tests 60/60 and native CTest 28/28 under synchronization validation. An in-game run with synchronization validation over planet-1500 had no hazards; its 16 load-time messages (`VUID-vkCmdCopyImage-aspect-06662` x10, `VUID-VkImageMemoryBarrier2-oldLayout-01212` x6, from `sevk_build_voxel_array` copying source textures created without transfer-source usage) match the 2026-12-15 validated run and predate this change.

Per-leg recorder laps, 1500 m/s vs hold (before the foliage change): recording-thread total 2.77 vs 1.39 ms, wait for the next launch 1.52 vs 0.35 ms; largest growth foliage (+0.38), prepare sort (+0.21), cascades (+0.12), shadow reuse prep (+0.12).

Upload batches without the present join (2026-12-16; `SE_VULKAN_UPLOAD_PRESENT_JOIN`, two interleaved pairs, flight legs):

| | no join (default) | join (`=1`) |
|---|---|---|
| planet-1500 median | 3.34 / 3.33 ms | 3.38 / 3.38 ms |
| planet-1500 fps | 216 / 216 | 211 / 213 |
| planet-hold, planet-500 | unchanged | unchanged |

Native CTest 28/28 under synchronization validation. An in-game run with synchronization validation over planet-500 and planet-1500 reported no VUIDs or hazards; at validation speed an upload rarely overlaps a pending present, so this check is weak. The pipeline census on planet-1500 shows the upload present join at 0 µs; `sevk_end_uploads` still waits about 1.6 ms a frame on the launch thread for the previous frame's recording.

Present overlap (2026-12-15; `SE_VULKAN_PRESENT_OVERLAP`, three interleaved pairs, default holds):

| | mode 1 (default) | mode 0 (join before acquire) |
|---|---|---|
| planet-hold median | 2.64 / 2.64 / 2.67 ms | 2.73 / 2.74 / 2.70 ms |
| rock-hold median | 3.49 / 3.51 / 3.51 ms | 3.50 / 3.51 / 3.51 ms |
| join before acquire | 0.003 ms | 0.90 ms |
| join before submit | 0.49-0.54 ms | 0.06 ms |
| recording total | 1.97-2.06 ms | 2.54-2.56 ms |

Presentation on this box slowed during the afternoon: this morning's committed DLL (1c30957) measured 2.71 ms on the planet with the same 0.9 ms join, against 1.92 ms at noon, while the GPU frame stayed at 1.40-1.47 ms in every run. The comparison above is within one session. Planet screenshots between modes differ by at most 3 levels; rock only by the flashing light. Native CTest 28/28 under synchronization validation; a validated in-game run (rock and planet holds, synchronization validation on, overlap active every frame) reported no VUIDs or hazards. Mode 2 (submit ahead of the present) makes `sevk_reflex_gpu --async` report WRITE_AFTER_PRESENT under synchronization validation and raised planet p99 to 16-17 ms in an earlier batch, so it stays opt-in. A first build excluded configurations with asynchronous submission requested; the plugin requests it although it acts only with decoupled present, so the overlap never ran in game until that guard was removed.

Voxel G-buffer recording on workers, started ahead of the shadow passes (2026-12-15; `SE_VULKAN_OLD_MAIN_AHEAD`, two interleaved on/off pairs, default holds):

| | ahead | at the G-buffer |
|---|---|---|
| planet-hold median | 1.91 / 1.91 ms | 2.22 / 1.95 ms |
| rock-hold median | 2.89 / 2.88 ms | 3.03 / 2.90 ms |
| recording thread, without the present wait | 1.43 / 1.42 ms | 1.77 / 1.57 ms |
| voxel lap plus worker wait | 0.03 ms | about 0.15 ms |
| waiting for the previous present | 0.23 ms | 0.10-0.16 ms |

The first G-buffer-time run was noisy; the second is the fair comparison. Recording the voxel phase on workers at the G-buffer alone (2026-12-14, same switches) left the frame unchanged: the recording thread waited about 0.08 ms for its workers. Planet screenshots between modes differ by at most 2 levels (same-mode pairs: up to 6); rock differs only by the flashing light. A validated run (rock and planet holds) reported no VUIDs with four workers ahead every frame. VoxelGpuTests 96, WorldPassGpuTests 552 and EnvironmentGpuTests 60 PASS under synchronization validation. Voxel page draws: voxel lap 0.24 → 0.20 ms, planet pixels within run noise. GPU actor source reuse and fallback hold: commit step 0.35 → 0.31 ms, no exceptions, frame unchanged.

Resident voxel cull plan-ahead (`SE_VULKAN_VOXEL_RESIDENT_PLAN`, two on/off pairs, 15 s holds):

| | on | off |
|---|---|---|
| planet-hold median | 2.03 / 2.02 ms | 2.21 / 2.18 ms |
| planet-hold fps | 450 / 453 | 419 / 431 |
| build-thread voxel step | 0.21 / 0.20 ms | 0.50 / 0.49 ms |
| rock-hold median | 2.85 / 2.81 ms | 2.79 / 2.81 ms |

Planet screenshots between modes differ by at most 3 levels. On rock the on/off difference (0.6-0.8% of pixels) is within the off/off control (0.96%), from the flashing light. VoxelGpuTests: 96 PASS. GuestDepthGpuTests fails "accepted froxel history reduces current center-pixel rejection" with this switch on or off, and with early depth, compressed arrays, cascade cull and near-to-far order all off, so none of these switches causes it.

Spectator flight, Pertam-Orbit world, product defaults, uncapped, 1920x1080, 20 s planet holds (median frame):

| change | median frame | GPU frame |
|---|---|---|
| baseline (9e00beb) | 3.66-3.76 ms | 1.82 ms |
| parallel voxel emission and material lookup | 3.36 ms | |
| shared constant block per cell and layout | 2.96 ms | |
| shadow-only cells with no updating cascade culled | 2.27 ms | 1.79 ms |
| voxel arrays BC7/BC3 copied from sources | 2.24 ms | 1.77 ms |
| early fragment tests for undithered voxel draws | 2.13 ms | 1.46 ms |
| DX11, same view (screenshots match) | 1.31 ms | 1.01 ms |

How each change was checked:

- **Picture:** resident on/off screenshots in one process (`SE_VULKAN_FLIGHT_RESIDENT_AB=1`) differ in 0.012% of pixels by more than 8 levels, against 0.288% for the off/off control. Early depth on/off (paired runs) differs by at most 3 levels across the planet frame. Compressed and normalized arrays differ by at most 2 levels in the planet terrain band.
- **Where the GPU time went:** with voxel draws scissored to one pixel (`SE_VULKAN_DEBUG_VOXEL_SCISSOR=1`), the voxel interval fell from 0.70 to under 0.05 ms, so it was pixel cost. Pipeline statistics showed 1.38 M fragment invocations for about 0.83 M covered pixels, falling to 0.92 M with early depth. Robust buffer access off and draw order alone changed nothing.
- **Tests:** VoxelGpuTests, WorldPassGpuTests and EnvironmentGpuTests exit 0 under synchronization validation, with no object leaks once the early twins were destroyed at shutdown. GpuSceneLiveTests: 183 PASS.

Full flight afterwards, same build, back to back (median frame / fps / time in frames over 50 ms):

| leg | Vulkan | DX11 |
|---|---|---|
| rock-hold | 2.78 ms / 333 / 0 | 3.02 ms / 322 / 0 |
| rock-150 | 2.17 ms / 407 / 74 ms (one hitch) | 2.08 ms / 473 / 0 |
| rock-600 | 2.17 ms / 396 / 0 | 2.22 ms / 425 / 0 |
| planet-hold | 2.09 ms / 440 / 0 | 1.31 ms / 715 / 0 |
| planet-500 | 2.60 ms / 327 / 121 ms | 4.55 ms / 183 / 125 ms |
| planet-1500 | 3.94 ms / 183 / 627 ms | 3.04 ms / 176 / 6,271 ms |

Deferring `sevk_end_uploads` behind the recording was tried and reverted. In paired runs the planet build thread stayed at 2.25 ms, because the wait moved to its next call.

The remaining planet gap is CPU-side. The recorder takes 1.76 ms, and a 0.53 ms launch gap waits on stage B.

## Anomaly owned-product demand — 2026-11-05

Implemented shared owner-attributed `BufferCatalog.SetConsumerDemand` /
`ReleaseConsumerDemand`, conservative legacy holds, dependency expansion,
DX11 producer admission and version-1 Vulkan epoch/frame product demand. The
existing motion-binding cache, frame fences, serialization and retirement remain
in place. Native vendor/upscale/probe requirements and raw guest/stage/tenant
motion-image reads override omitted host motion demand. The twelve local
consumers declare idle state through an optional reflection adapter.

Validated Release native SHA256:
`75D93F5FD9FB5A84232701F650EC0BF6A0CAF45EF148EE1D8A8634ED19DA91A7`.
Evidence is retained in `TestResults/AnomalyDemand`:

- `demand-cpu.log`: 14 owner/replacement/dependency/legacy/concurrency checks.
- `demand-gpu.log`: 178 actual-core checks, synchronous and pipelined recording,
  idle production counts, unpublication, resumed history, stale frame/epoch,
  raw consumer backstops and pixel oracles; validation enabled, zero errors.
- `demand-legacy-gpu.log`: 117 checks against the original native library.
- Native build/CTest: 27/27 with the private core/synchronization layer.
- DX11 catalog fixture: 143 checks for each of net48 and net10.
- Core, DX11 companion, Vulkan and all twelve migrated consumers build for both
  managed runtimes. GuestRuntime and focused frame/color/stage/portable gates pass.

These gates establish the tested demand/lifetime behavior, not the full live
acceptance matrix. Enabled-effect quality comparisons, wider live DX11 transitions,
actual device-loss faults and ordinary performance qualification are distinct.

Benchmark control corrections: inherited borderless mode produced 5120x1440
captures despite a 1920x1080 request; those runs were rejected. Hidden/unlocked
runs, failed exclusive acquisition and captures with late welcome/GDPR dialogs
are diagnostic/rejected. The private harness now fixes windowed dimensions,
suppresses startup prompts, audits active/screens/camera/environment, pins input
artifacts and aggregates actual completed-Present intervals, including pooled
P95. Profiling FPS is never ordinary throughput evidence. Presentation pacing
must be inspected before attributing a measured ratio to Anomaly.

The interrupted November comparison retained five authenticated runs in
`TestResults/AnomalyDemand/paired-f0e6c6b90a2b496a9ea93c6827275faa`.
The first complete round measured 15.566 ms / 16.226 ms P95 for Vulkan alone,
15.827 / 16.253 ms with Anomaly, and 15.195 / 16.287 ms with the idle stack.
Mean queue-Present call time was 13.8-15.0 ms across the available runs. Treat
those results as presentation-paced partial evidence.

December 3 continuation: the installed game had a new renderer assembly. Vulkan
preflight refused the November shader package. A fresh stock inventory matched
all 217 source hashes and all 20,736 variants by ID, stage, entry, defines and
vertex layout. All 1,401 packaged SPIR-V and metadata pairs rehashed correctly.
A private package refreshed the catalog and coverage identity for that exact
assembly. Production assets and validation checks were preserved. The refreshed
Anomaly build passed 15 CPU checks, both 143-check DX11 catalog runs, and all 178
Vulkan demand checks with core and synchronization validation enabled. The new
CPU check covers immutable snapshot reuse between consumer declarations.

The December three-round comparison passed the idle framework budget in
`TestResults/AnomalyDemand/paired-52a4e503d9da4eb8821cf12be8bb5ea8`.
Pooled completed-Present intervals were 12.673 ms mean / 16.188 ms P95 for
Vulkan alone, 11.187 / 16.130 ms with Anomaly, and 12.544 / 16.128 ms with the
idle stack. Both treatments were within the 5% mean and P95 ceilings. All six
treatment samples reported `None` and no legacy holds. Reviewed first-round
captures match the intended interior framing and show no startup dialogs.
The baseline remained presentation paced, and this comparison establishes the
budget for the tested windowed configuration. Full-speed headroom and the
live enabled-effects matrix require separate evidence.

## Vulkan-only presentation investigation — 2026-12-03

The historical ordinary Pertam-Orbit runs completed Presents in 3.632 and
3.698 ms on average with a 0.275 ms mean queue-Present call and 2.83/2.82 ms
GPU timings. Both used fullscreen and explicit asynchronous submission. The
December windowed controls use a different game build, renderer and loader
revision, and locked interior view. Their queue-Present call means range from
8.60 to 12.88 ms, with GPU samples between 3.15 and 3.37 ms. The wider gap is
at the presentation boundary.

Explicit async submission on the December windowed control measured a 15.451 ms
mean interval and 14.552 ms inside Present. The same scene and binaries at
1920x1080 fullscreen, requested 240 Hz and Windows-reported 239 Hz, measured
14.055 ms with 12.650 ms inside Present. Both used mailbox with three images
and VSync disabled. `Vulkan-90e91ab263be49ab8ca025a3285b7d8e` and
`Vulkan-980d426834664bfa82da894493c1bce8` hold the evidence. The historical
save/camera replay `Vulkan-7e60dd58116b45c4ae86415cfabddf4b` matched the locked
inputs but retained only 588 valid frames, below the audit minimum.

Forcing immediate mode originally exposed a separate bug. The diagnostic
request armed the display tearing-release state, so BeginFrame recreated the
swapchain repeatedly. The invalid diagnostic finished at generation 3,523.
The fix separates the override from the display service's armed state. The
new HWND test fails with the pinned pre-fix DLL, passes with the fix and
confirms eight successful presents on one swapchain generation. Release CTest
passes 28/28 with core/synchronization validation enabled. The ordinary
mailbox samples used generation 2 and are independent of the override bug.

The repaired windowed immediate sample `Vulkan-a5a213421d5b4ddbbaba77461abfe351`
retained generation 2 over 2,569 completed intervals and passed the locked-frame
audit. It averaged 11.675 ms (16.17 ms P95), with 9.418 ms inside Present and
3.25 ms of sampled GPU work. This confirms the override repair in the game and
shows that selecting immediate alone does not restore the historical cadence.
The fullscreen immediate attempt retained generation 2 but captured only 60
frames and was rejected for performance comparison.

A process-local Steam Vulkan overlay suppression control
`Vulkan-9e72287c22464dd884ee4ff269cbb64c` verified the overlay module was absent.
It averaged 13.928 ms per completed Present, with 12.436 ms inside the call and
3.367 ms on the GPU. This still shows presentation backpressure. The run's
`effective-vulkan-settings.json` confirms all 45 current advanced settings are
enabled, including async submit/present, two build stages, pipelined recording,
native scene and cell work, resident GPU opaque policies, packed/dense visibility,
recording caches, parallel recording and fused retained work. GPU ownership
was active with 6,338 resident actors. Future idle benchmark runs request async
submission explicitly and verify the full 30-second interval coverage.

The optimized settings are effective, but the current environment has no
qualified reproduction of the November mean below 4.17 ms. The present-call
cost explains most of the difference. The measurements do not isolate a driver,
OS compositor, game, or renderer-revision trigger. The historical and current
runs report different Vulkan loader/device versions. No hash-matching archive
of the November native and managed binaries was found in the local build and
benchmark artifact directories, so a same-session binary comparison was unavailable.

## Idle Anomaly stack: native motion recording — 2026-11-03

Confirmed a CPU recording cost on the private Pertam interior fixture with the
user's idle plugin stack. All ordinary runs used 1920x1080, VSync off, a
triple-image swapchain, product rendering defaults, 45 seconds of gameplay
warmup and 30 seconds of sampling. Managed plugin, harness, asset tree, source
checkpoint and plugin settings were held constant; native DLL hashes distinguish
the treatments. Captures show the same saved interior view. These are separate
unpaused runs, not randomized repeats or a claim of physical scanout FPS.

- Original native DLL: **137.00 FPS**, 7.299 ms mean interval, 9.253 ms p95;
  3,845 accepted telemetry frames. GPU 3.608 ms; main recording 4.001 ms.
  Run `Vulkan-82705ca33eab489e941d89b77cfa9e41`.
- Tracked-generation batching correction alone: **132.69 FPS**, 7.537 ms mean,
  11.200 ms p95; 3,739 accepted frames. GPU 3.510 ms; main recording 4.030 ms.
  Run `Vulkan-f9ad457382684025be98c84a593ca671`. This did not demonstrate a
  performance improvement; retain it as a validated Anomaly backend gap fix.
- Indexed motion binding cache: **156.77 FPS**, 6.379 ms mean, 8.144 ms p95;
  4,417 accepted frames. GPU 3.527 ms; main recording 3.122 ms. Completed native
  present-call cadence independently measured 156.96 FPS.
  Run `Vulkan-1d493d46a1954df4952a9d6dda5501ff`.

The final observation is 14.4% faster than the original and 18.2% faster than the
generation-only treatment. It does not recover the full Vulkan-alone throughput.
A separate instrumented Vulkan-only control measured 215.8 submitted frames/s;
do not present that diagnostic as an ordinary FPS benchmark.

Attribution: instrumented run `Vulkan-68e1f5eac51342d58c1efa18e4f65da3` measured
Anomaly's frame callback at 0.182 ms, preparation at 0.043 ms and each guest gate
below 0.001 ms. Upload close waited about 6.020 ms behind earlier recording.
The subsequent native profile (`Vulkan-324957a22af347ae94e5e7dba5c2fd52`,
`TestResults/idle-motion-record.json`) isolated object-motion recording at
3.5125 ms across 3,877 warmed frames. Its sampled command-API scope observed
about 43,645 calls/frame across all passes. Scopes overlap and include profiling
overhead; neither their sum nor their inverse is ordinary frame throughput.

`record_indexed_motion` now caches unchanged pipeline/raster/vertex/index state
locally within the recording call. Draw order/counts, push constants, shaders,
motion/history outputs, barriers, frame fences and guest exclusion are preserved.
This follows Vulkan's command-buffer-local binding rules ([pipeline binding](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBindPipeline.html),
[vertex binding](https://docs.vulkan.org/refpages/latest/refpages/source/vkCmdBindVertexBuffers.html)).
`SE_VULKAN_MOTION_BIND_CACHE=0` retains the uncached diagnostic lane.

Validation: cached and uncached `GpuSceneLiveTests --motion-only` each pass
429 analytic motion/ownership checks, including OLD/NEW instancing, deformation,
camera/actor history and asynchronous growth to 4,096 actors. All 41 captured
RGBA16F motion products have identical SHA-256 values between lanes. The final
cached gate explicitly requires validation enabled and reports zero core and
synchronization errors. Logs and pixel hashes are in `TestResults/idle-motion-*`.
The tracked-generation extension separately passes 103 actual-core GPU checks,
including merged-run count selection, hidden work, conditional spotlights,
recording modes and unregister restoration. Both managed runtimes build.

The tested native SHA-256 is
`F751BDC927D2B015AF0DF9F673CA09A009779E44109B50157A781CD3FB67C49E`.
The canonical Release native deployment stages that exact DLL in
`Assets/Native/win-x64`; generated SPIR-V matches the benchmark's pinned shaders.
No original save/profile was loaded or edited. Two preliminary after launches
were stopped before sampling when artifact hashes differed; they are excluded.
Machine-readable comparison: `TestResults/idle-plugin-investigation.json`.

Remaining host work is recorded in Anomaly's Slice AI, Framework-gaps and shader
wiki canvas: explicit shared product demand with legacy catalog-reader behavior,
history reseeding and DX11/Vulkan epoch parity. Native motion still records
thousands of indirect draws and prepares actor history when the host publishes
velocity. Further replay batching/piggybacking must preserve the actual submitted
draw population, ordering and motion oracle; disabling products or removing the
guest semaphore is not an accepted substitute.

## Visible Rich HUD terminal with DLAA — 2026-10-16

The earlier triangle, clipping and ordering corrections did not fix the actual
DLAA presentation path. A private copy of the Pertam Orbiter save, Anomaly,
Rich HUD Master and SE-DLSS reproduced the user symptom: `OpenMenu` registered
successfully, the renderer received 164 PostPP triangles and queued 164 packets,
and NGX reported `NGX evaluating`, but the screenshot contained no terminal.
With Anomaly alone, the same terminal was visible.

NGX evaluates AfterTonemap before the PostPP stage, and final composition selects
its output instead of the later postprocess image. PostPP now draws after scene
composition and temporal processing, before sprites, at output resolution.
Composed depth is retained and copied for soft-particle sampling; output-format
pipelines preserve premultiplied blending and depth testing. Generated presents
replay the same overlay outside the interpolated scene image.

The same saved-world/menu scenario now visibly shows the terminal while NGX is
evaluating. The corrected run enabled Khronos core/synchronization validation
(`enabled=True; available=1`) and reported no Vulkan validation errors.
Evidence: `TestResults/HudRoute/before-dlaa.png`, `after-dlaa.png`, and the paired
`before-packets.json` / `after-packets.json`. The trigger uses Rich HUD's public
`OpenMenu` API; this is terminal rendering evidence, not a keyboard F2 test.

PostprocessGpuTests (179 checks), TransparencyGpuTests (149 checks) and the
non-NGX HudBillboardGpuTests pass with validation enabled and zero errors.
Release native CTest: 15 passed, one unrelated GPU opaque reference skipped.
Optional headless NGX readback assertions preserve 338 HUD pixels in both DLAA
and Quality mode, with zero HUD history pixels after closing, but that process
fails during native NGX teardown. The same shutdown access violation is present
in the unchanged before-run and the corrected in-world run. Those NGX runs are
not clean-exit test passes; fixing driver teardown is separate from this render
route correction.

Fixed 2026-12-24: the driver's `NVSDK_NGX_VULKAN_Shutdown1(device)` export overwrites
the first bytes of the `VkDevice` object, which hold the loader's dispatch pointer, so
the later `vkDestroyDevice` crashed. SE-Vulkan now calls `NVSDK_NGX_VULKAN_Shutdown`.
`SceneSubmissionGpuTests --sert-scene-only` runs Ray Reconstruction and exits 0 with
zero validation errors.

## Rich HUD near-plane billboards — 2026-10-16

Rich HUD Master places its PostPP triangles on `IMyCamera.NearPlaneDistance`
(0.05 m). Keen's billboard rasterizer leaves depth clipping disabled; Vulkan
previously clipped these primitives. With the stock complementary infinite
projection, the focused GPU reproduction produced 338 red pixels at -0.05 m
but zero at -0.049999 m. Enabling queried core `depthClamp` on billboard
pipelines restores 338 pixels in the latter case. Depth tests and read-only
depth attachments retain their existing settings. Other pipelines retain
their clipping state. Required-feature bit 14 reports depth-clamp support.

Keen also deliberately preserves LDR/PostPP submission order. Vulkan now keeps
that order, preventing distance sorting of coplanar background/text/cursor
layers. The earlier triangle snapshot/atlas UV fix remains in place.

`HudBillboardGpuTests` passes all three plane cases plus an installed-texture
transient `MyTriangleBillboard` through production scene conversion (338 pixels)
on NVIDIA GeForce RTX 5070 Ti, with Khronos core/synchronization validation
enabled and zero errors. Result: `TestResults/HudBillboardGpuTests/result.json`.
`BillboardPacketTests` passes snapshot, atlas UV, degenerate triangle, ordinary
quad and 32 transient HUD layer-order checks. Existing transparency (149 checks)
and postprocessing (179 checks) GPU suites pass with zero validation errors.
Release native CTest: 15 passed, one unrelated GPU opaque reference skipped;
mock device preflight now checks missing/enabled depth clamp. Both managed
targets build and deploy with matching native assets to Pulsar Local.

The complete F2 menu interaction in a running world remains unverified.

## DLSS internal-resolution alignment — 2026-10-15

Managed world setup previously used the DRS-only dimensions while native EndFrame
later replaced the fraction with NGX/FSR's mode scale. Balanced therefore rendered
1114x626 images using 1920x1080 frame/postprocess constants. The new additive
`sevk_resolve_render_resolution` export applies the same native mode precedence and
rounding before managed frame/light-tile/SSAO/HBAO setup. Stock `Screen.drs` is unity
for Vulkan's exact-sized targets, avoiding a second scale during SSAO reconstruction.

Release native CTest: 15 passed, one unrelated GPU opaque reference test skipped.
`WorldPassGpuTests`: 496 checks passed with the bundled Khronos validation layer,
including NGX mode changes, immediate disable, matching frame dimensions/light tiles,
and unity SSAO coordinate scaling. These NGX planning checks do not evaluate DLSS.
`PostprocessGpuTests` also passes, including fractional-resolution output checks,
with zero Vulkan core/synchronization validation errors.
Managed net48/net10 Release builds pass with zero warnings/errors; both builds and
the native library were deployed to Pulsar Local. The native SHA-256 is
`336A0FB6BEF00D0AB694C98467BF09478CD252A4BBB98DBF96072944A0CA3606`.
Live game DLSS-versus-DLAA visual verification remains pending after restart.
Build/test logs are in `artifacts/dlss-resolution-*.log`.

## Celestial scene-depth regression — 2026-10-15

The Anomaly celestial guest draw used a writable pipeline with a read-only depth
attachment, a sampled-depth descriptor declaring a different layout, and a
discarding depth store operation. Its loaded HDR attachment also lacked the
required read dependency. These contracts are corrected in `Native/src/guest.inc`.
Vulkan 1.4's `STORE_OP_NONE` preserves the unchanged depth attachment without a
store write; subsequent fragment and compute consumers retain their input.

`Tests/EnvironmentGpuTests/CelestialDepthRegression.cs` submits an actual celestial
draw over opaque geometry, then reads depth through a later guest pass and compares
all depth bits against a frame without that draw. The original native library
fails core/synchronization validation; the corrected library passes all 50
environment checks with zero errors. `Tests/GuestDraw` also passes both hardware
pixel checks with validation enabled. Logs are in `TestResults/CelestialDepth-*`.
These establish the repaired GPU contract; they do not establish that the user's
exact camera-dependent Pertam corruption has been reproduced or eliminated.

The subsequent private Pertam run with Anomaly, DLAA and Final Frontier exposed
NGX output transfer-clear hazards and an access violation at renderer shutdown.
The NGX output barriers now cover compute and transfer writes. Explicitly owned
parameter maps are released before NGX shutdown, following the lifetime contract
in NVIDIA's `nvsdk_ngx_vk.h`. These use the same saved-camera integration route
for their final verification; the focused celestial test remains separate.

The final integrated replay reports validation enabled, zero errors and 2,813
presented frames. The nearby reverse view renders normally. An access violation
at `NativeBackend.Dispose` remains during shutdown despite correcting parameter
lifetime ordering; the same failure occurred before these changes. This is not
a clean full-session acceptance result. The exact screenshot pose remains
unverified. The private fatal process was terminated after its evidence was saved.

Recorded through 2026-10-05 against installed Space Engineers **1.210.014**, Windows x64, NVIDIA GeForce RTX 5070 Ti. The loader reports **1.4.341** and the selected device **1.4.351**. These are implementation checks; the complete Creative acceptance gate is tracked separately in `Acceptance.md`.

## Build, packaging and bootstrap

- Managed Debug and Release build net48 and net10.0 with zero warnings/errors. Deployment copies `plugin.dll`, `plugin.xml`, both native platforms, six SPIR-V shaders and compiler tools into the corresponding Pulsar Local plugin folders.
- The installed Pulsar manifest parser accepts the permanent GUID, Windows/Linux platforms and **CLR,CoreCLR** runtimes. Its actual source compiler compiles the repository sources for both Legacy and Interim. Publication metadata still needs a real project commit and immutable asset distribution.
- Bootstrap tests use the installed original `SpaceEngineers.exe`: pinned factory signature/IL, stack-compatible replacement, preserved dedicated/null branches, idempotent patch and changed-fingerprint rejection. They also cover missing/malformed/XXE configuration, atomic replacement, stale config writes, session recovery/retry and Display draft/resolution transactions.
- `RenderProtocolTests` exercises the production frame processor with real VRage update frames: ordering, retained draw replay, state-once behavior, skipped frames, persistent ownership, one disposal per message, nested ownership and render-thread queue reuse. Animation timing also covers measured time with the stock 66 ms clamp, positive fixed-step overrides, negative pause and resume without a time jump. All 17 checks pass.
- All 28 installed HLSL compiler checks pass with pinned DXC/SPIRV-Tools, including source/include/tool-sensitive cache keys, corrupt caches, Vulkan 1.4 validation, reflected bindings/layouts, UAV counters, immutable batch snapshots and installed sprite VS/PS. The full installed runtime catalog's conversion evidence is recorded below; native pass integration remains separate.

The preloader finish callback must remain BCL-only. A real startup caught a render-settings static initializer running before `MyVRage.Platform` existed when runtime Harmony hooks were installed too early. Hooks now install at the initialized renderer factory before device creation.

## Native and scene rendering

Windows native Debug and Release each pass all three CTests with Khronos **core and synchronization validation** enabled. The private official validation package lives under `Native/build/validation/Bin`; no global Vulkan SDK installation was made. GPU assertions cover sprites, geometry, reversed depth, midgray gamma, cutouts/dither, LCD gamma, local lights, cascaded shadows, additive depth behavior, capture, resize/minimize and resource retirement. The standalone HWND test loads no D3D11 module.

Native preflight tests independently reject a mocked Vulkan 1.3 loader/device and each of the six missing required features before device creation. An API 1.4 device with every optional host-copy/local-read capability absent reaches the mocked device creation call with all used features explicitly enabled. Instance cleanup is asserted on rejection. Optional capabilities are queried from Vulkan 1.4 features/properties and reported separately; they are neither required nor enabled.

GUI textures retain the installed FontDataPA premultiplied bytes; raw GUI RGBA receives the stock gamma-2.2 premultiply preprocessing in a separate cache variant. Sprite tint and alpha blending operate in linear space with sRGB attachments. All **27** production packet/cache checks pass, including stock HalfVector4 packing, complete DDS mip chains and separate GUI/world cache variants. Independent installed-font BC7 base-level and mip-two edge samples agree with the reference blend within two byte values, with zero validation errors. These checks establish the blend formula, while live glyph placement and full UI comparison remain separate.

The managed/native bridge passes real ABI packing, Vulkan 1.4 preflight, GPU red sprite/blue mesh pixels, offscreen target upload, counters, resource destruction and minimized/restore checks. Required features are explicitly enabled, including shader demotion, which validation caught during bring-up.

Installed MWM/DDS scene tests pass for armor and astronaut models, actor parenting/visibility, copied instance and skeletal arrays, deformation, skybox cube faces, local-light parent/offset behavior, texture-thread ownership and scene unload. DDS parser regression cases pass.

`Tests/WorldGpuSmoke` uses the production managed scene and native engine, rather than a stand-in renderer. Its six-frame run submits **22 mesh draws** and uploads **233,870,400 bytes**, with validation enabled and **zero errors**. Real armor changes 12,677 pixels, an added astronaut 1,160, a red point light 11,990 and skybox content all 65,536 pixels. Hiding actors restores the empty image. Unload leaves zero scene meshes/textures and one native built-in fallback texture. Captures and measurements are in `../artifacts/world-gpu-smoke/result.json` and adjacent PNGs. This headless scene check does not establish live gameplay acceptance.

Linux Debug and Release libraries cross-compile from Windows using SHA-verified Zig 0.14.1. ELF64 exports and glibc dependencies were inspected. Linux runtime/headless and X11/Wayland game tests remain pending until a suitable Linux host is available; CI can skip GPU tests with exit code 77 when Vulkan 1.4 is unavailable.

The Linux compiler bundle is packaged with pinned upstream DXC and a cross-built `spirv-val`, including runtime libraries/licenses. It retains DXC's `bin`/`lib` layout; the managed Linux path repairs executable bits lost in Windows packaging. The upstream DXC executable requires **glibc 2.34**, independently of the native renderer's glibc 2.31 build target. Compilation tools are optional for startup, which consumes compiled SPIR-V. This Windows host has no WSL installation, so ELF inspection and cross-compilation do not establish Linux execution. `scripts/verify-native-assets.py` checks PE/ELF x64 architecture, all **21** ABI exports on both native platforms, and hashes in `TestResults/Native-FinalAssets.json`.

## Actual isolated game launch

The Windows startup harness copies Pulsar into a new `TestResults/WindowsStartup/<id>` directory with its own Local plugins, profile and game user data. It does not load or write existing profiles/worlds. Vulkan attaches to the actual game HWND, with native screenshots taken through the game render-message path.

Run `bd757e56c8324e779636288e9b6416cc` presented **8,111 frames** and **7,557,405 sprite draws**, loaded 18 fonts and 1,613 textures, and reported zero core/synchronization validation errors. Its `Reports/menu-native.png` shows the readable first-run welcome screen. Cyan horizontal lines are stock `Content/Textures/GUI/Screens/main_menu_overlay.dds` artwork, retained by the static menu bypass.

That run exposed Pulsar Legacy's forced process kill in its `ExitThreadSafe` patch, which bypasses renderer disposal and retains the recovery journal. The Vulkan-scoped integration preserves vanilla orderly shutdown while Vulkan is active. Follow-up run `69e71b779d414bdaad02dfcee67cad82` exited **0**, executed harness disposal and process-exit callbacks, closed the game log normally and removed the healthy Vulkan session journal. It presented **7,937 frames** and **7,601,265 sprite draws**, with zero core/synchronization validation errors. DX11 retains Pulsar's original exit behavior.

The actual game process loads D3D11/DXGI modules, including overlay-related modules. Module presence cannot establish whether a D3D11 device was created. `Tests/D3D11DeviceObserver` instruments the installed SharpDX native creation call sites through a test-only preloader. Its 13 checks include a real CPU WARP positive control recorded as one successful call. During isolated Vulkan run `7b5c08a1f401445aa7db54d0b2fc31ee`, the loaded SharpDX assembly was stamped and observation was ready 11 seconds before renderer initialization, with zero creation attempts observed. This establishes absence of game managed SharpDX creation calls in that run; native overlay calls remain outside its scope. The observer is kept out of normal deployment.

The first actual Creative attempt exposed world-transition font lifetime and a fixture session-defaults loading failure. Font definitions now survive scene unload. The harness explicitly disables current encounter generators, initializes the public block-limit objects omitted by the legacy new-session API, creates only the selected private save path and disables cloud saves. Failed world loads are not counted as playable acceptance.

Follow-up Creative run `f84e024a7a86453385e8084cd084e3ab` reached a real ready/offline session with **86 large-grid blocks**, **9 small-grid blocks**, an astronaut/local player, working powered LCD and measured gravity **(0, −9.81, 0)**. It captured overview, LCD and player HUD, then unloaded the scene and exited orderly. Final counters are **5,182 presented frames**, **896,620 mesh draws**, **2,488,292 sprite draws** and zero core/synchronization validation errors. Scene unload leaves zero actors, instances, models and meshes while retaining 18 device-lifetime font definitions. The observer remains ready/stamped with zero managed D3D11 creation calls.

Capture review identified two LCD gaps: the camera viewed the back of the panel, and the generated-texture budget stayed zero because Windows normally populates it during DX11 device creation. Vulkan now supplies a scoped conservative generated-texture budget, and inactive LCD material surfaces are hidden. Subsequent matched-save captures below establish front-facing text/sprite/clipping delivery. CPU skinning and expanded instance uploads remain throughput limitations; cumulative uploaded bytes are not resident memory.

Windows Interim run `6f0adc4f60d84989bd242e0adc51e5a5` independently boots the actual game on **CoreCLR 10.0.11** with its installed dotnet-compat core. It presents **6,739 frames**, draws **4,653,913 sprites**, captures the main menu and Display selector, exits **0** and clears the healthy journal, with zero core/synchronization errors. The compatibility exemption is limited to the verified core plugin identity/contracts. The Display capture shows Renderer above adapter controls and a visible restart notice; cancel retains the requested Vulkan choice.

Interim transaction run `0d0fce4dcb814abfa7776de9735e571e` exercises actual Display OK and resolution confirmation: renderer-only OK, NO rejection with resolution revert, YES acceptance, restoration of the private resolution and persistence of a DX11 request while Vulkan stays active. It presents **10,547 frames**, exits **0**, clears the journal and reports zero validation errors. Its subsequent private DX11 restart uses `VRageRender.MyDX11Render`, leaves the native asset unloaded and commits a Vulkan request through Display OK. The stock Pulsar DX11 exit code is −1 because its force-kill behavior remains enabled. The following Vulkan restart `ee0c2555a57e465ead2bcd87df9fe725` reads that persisted request, presents **7,160 frames**, exits **0** and clears the journal, with zero validation errors. Both restart directions therefore have actual-game evidence.

Interim run `20f32274e2964045bdbc25d4449a4907` additionally lets the real **60-second resolution confirmation expire**. The native window returns from 720×480 to 640×480 and the Vulkan draft is discarded while requested DX11 remains persisted. The actual Pulsar config buttons open the populated status report, write it to the game log and scroll to lower coverage/recent failures. Healthy Retry leaves the active-session journal and retry generation intact. This run presents **17,133 frames**, exits **0** and removes the journal, with zero validation errors. Testing exposed and fixed the template's null instance-button binding and the healthy-session retry journal removal.

## Matched Creative captures

DX11 run `f7ceb97844a5402b868d545a5dc5bcc3` and Vulkan runs `e853ebe7eee8413399877d770300465e` / `900c43f91988436cbdb8f3cbc68bba6f` load copies of the identical initial private snapshot from `b56482a2b9894fdab9630a20bb9460ee`. Camera positions, 640×480 dimensions and timed LCD content match. Both backends load 91 large-grid blocks, nine small-grid blocks, the same fixture astronaut and a local playable character. Gravity is `(0, −9.81, 0)`, the external LCD is powered, the real door reaches maximum opening 1 then closes to 0, and the real turbine RenderDirect component receives approximately 3,900 animation commands. Five delivered PNGs cover overview, animation, LCD text, rotated/clipped LCD sprites and player HUD.

The first matched Vulkan run presents **5,907 frames**, **1,350,458 mesh draws** and **2,586,850 sprite draws**, with zero core/synchronization errors. It proves the corrected LCD logical viewport: physical size remains 512×512 while stock `AspectRatio` scales sprite coordinates and scissor endpoints. Native and bridge assertions cover nonuniform rotation/scaling, clipping and invalid logical dimensions. The original offscreen ABI export remains available.

Review then found the stock material emission multiplier was absent: installed `Environment.sbc` sets `BloomEmissiveness=120`, and installed `Lighting/LightDir.hlsl` multiplies emission by it before tone mapping. The scene now copies that scalar from the pooled postprocess message and multiplies per-material emission once. A regression mutates the original message after dispatch and checks a material value of 0.5 becomes 60. The message remains **Pending** because adaptive exposure, bloom and other settings are not implemented. Follow-up run `900c43f91988436cbdb8f3cbc68bba6f` delivers all five images, presents **5,470 frames**, **1,322,860 mesh draws** and **2,341,645 sprite draws**, with zero validation errors. Unload leaves zero scene actors/instances/models/meshes, retains 18 device-lifetime fonts, closes the log normally and clears the healthy journal.

Qualitative comparison confirms corresponding platform geometry, paint hues, skybox orientation, construction stage/preview, turbine, door, font/HUD placement, LCD text layout, rotated bar and scissor boundaries. Brightness and material response visibly differ: fixed ACES exposure differs from DX11's adaptive exposure, and full metallic/gloss lighting, probes and postprocessing remain pending. These images establish a working controlled scene, not pixel parity or the entire acceptance checklist. The observer is ready before render initialization: Vulkan records zero managed SharpDX device creation attempts, while the matching DX11 run records eight successful calls. Native overlays remain outside that observation scope.

## Native captures and moving-actor regression

RenderDoc 1.46 was enabled only in private fixture run `d87a33f8bacb4e038d9b2bdcfa7a1112`. Two native `.rdc` files record the world and LCD sprite frames. The world capture's structured call trace contains **5 `vkCmdBeginRendering`**, **2,181 `vkCmdDrawIndexed`**, **28 `vkQueueSubmit2`** and **1 `vkQueuePresentKHR`** calls. Extracted thumbnails show the scene and LCD. This establishes actual native Vulkan commands; replay was not verified. That run's movement exercise used ordinary inputs on an uncontrolled NPC and produced no motion, so it is not an accepted simulation run.

The fixture now uses the stock copied `MyMoveNetCommand` path through `CacheMove` and follows the astronaut with a spectator camera. It also deletes the nine-block small grid and checks that the grid closes. Expanded Vulkan run `f2a8c31feae84e109a9822a4ed52d97c` and DX11 run `ff2db8a899d447ae8b40f06ddfd1b86e` both record **17.58 m** of horizontal travel, successful deletion, door animation and six delivered captures. However, the walking astronaut appears only in the DX11 image. These counters alone do not satisfy visual acceptance.

Diagnostic run `cb508145416e47fd861e9b6699d1c5dd` identifies a stale render transform: valid 81-bone palettes and bounded local skin geometry remain at `(2, 0, −1)` while physics moves the astronaut to approximately `(2, −1.25, −9.92)`. The proxy's pooled `MyRenderObjectUpdateData` does not clear presence flags in message `Init`/`Close`; DX11's postponed-update manager performs that cleanup. Vulkan now applies the packet synchronously, gives a world matrix the stock precedence, and cleans presence flags even for missing actors. The scene regression reuses one packet across a child-local update, a parent-world update and an unknown-actor update, checking both propagation and cleanup.

Corrected run `a9c6760713944c16b67ebbdd1f1b2c66` visibly renders the walking astronaut. Recorded render positions follow physics and the 81-bone palette produces changing bounded geometry. The slower walk covers **12.11 m**, the small grid closes, the door opens to 1 and closes to 0, and the turbine receives 4,325 animation commands. All six PNGs are delivered. The run presents **8,008 frames**, **1,061,237 mesh draws** and **2,979,304 sprite draws**, with zero core/synchronization validation errors and zero observed managed D3D11 creation calls. World unload leaves zero actors/instances/models/meshes, retains 18 fonts, and orderly shutdown clears the journal. The tested net48 assembly SHA-256 is `582A59716FDDD55F3F527201B8F145C90FF939FE7A5CCB1581CEDEB5C382CBD6`. This closes the disappearing-astronaut regression; final billboard/light/in-world selection checks use the later bundle below.

LDR/PostPP billboard composition is now explicitly skipped and counted as pending, along with custom-projection packets. It is no longer substituted by a standard world pass. A scene regression verifies both unsupported buckets produce no draws and increment the pending counter. Standard/additive status retains its last actual submission frame rather than advancing from historical counters or skipped packets.

Final Vulkan run `9107b52d98564801819aa8b1feee29cb` adds **12,966** standard/additive-bottom/additive-top calls through the real game API, with **7,830** native billboard submissions observed. It exercises overlapping red/green/blue fixture quads, point-light color/radius and spot-light color/range changes, and actual Display Cancel/OK in the active world. Cancel discards the draft. OK persists requested DX11 while Vulkan remains active, reports a restart, and leaves the world ready. The astronaut travels **12.11 m**, small-grid deletion succeeds, the real door cycles and the turbine receives 4,322 commands. All six PNGs are delivered; the walking astronaut, changed lighting and overlapping billboard quads are visible.

This run presents **7,906 frames**, **1,059,478 mesh draws** and **3,174,109 sprite draws**, with **zero core/synchronization validation errors**. The observer is ready before renderer initialization and records zero managed D3D11 creation attempts. World unload leaves zero actors/instances/models/meshes and retains 18 fonts. Graceful disposal clears the Vulkan journal despite a pending DX11 request. The final net48 assembly SHA-256 is `1E3DF715A5AD4D9C40D4A288D25F976CCDBD5EEEAFF187637B9C291D5FFC4CE8`; the Windows native SHA-256 is `B2C6C06C6C889BE175EB8B96012D7F268CC3F1B048CB3FA16E9A298A501A8A41`. Both Pulsar deployment folders match their Release DLL, manifest and all 32 packaged assets. Debug/Release managed targets and real Legacy/Interim source compilation pass after the final changes.

Matching final DX11 run `2e963415aa2a425e8c1a62971a8282fb` uses the identical initial snapshot and final harness. It records the same **12.11 m** travel, **12,966** billboard API calls, 4,322 turbine commands, successful small-grid deletion, changed lights, six PNGs and in-world Display Cancel/OK. It persists requested Vulkan while DX11 remains active and the world stays ready. Native assets remain unloaded; the observer records **eight successful D3D11 creation calls**. Reviewed overview/walking/LCD comparisons show corresponding geometry, poses, billboard placement, HUD, text and clipping. Stock PostPP icons remain absent under Vulkan by design of the pending composition path. Fixed-exposure brightness, bloom, specular response and full transparency remain visible parity gaps. Both private game processes have ended.

The controlled Windows Creative slice now has simulation and native-rendering evidence. This does not close broad gameplay, every material/effect permutation, complete graphics-quality behavior or live Linux acceptance. Those remain explicit in `Acceptance.md`, status and the message registry.

## Vanilla shader conversion

The current **1.210.014** renderer's CPU cache/material builders and runtime geometry layouts capture **20,736 unique variants from 118 entry-point files**. The inventory hashes all **217** shader/include/configuration files and explicitly classifies five obsolete, unreferenced HLSL files as excluded. There are zero unexplained HLSL files. A second capture exactly matches the canonical inventory. Capture never invokes shader/device creation.

The canonical bulk run validates **20,736 / 20,736** variants with **zero failures**, targeting Vulkan 1.4 and taking 1,256 seconds. The complete report is `TestResults/ShaderSuite/Canonical/results.json`. DXC emits SPIR-V 1.6; SPIRV-Tools validates Vulkan 1.4 scalar layouts. Source hashes are checked before/after compilation and each artifact dependency matches the captured raw source. The independent final tool fingerprint matches every result: `39a4a7347e870c99bc68bd6a07437e6bdb62032ff871fc47e9549e855ced5510`. The installed renderer assembly fingerprint is `b4a6502f913b70e53c8f715bfc6dfebef2ae9e87be52a95c84eb7c5fedcdde3b`.

Full cross-stage verification checks **9,528** material VS/PS pairs and **11,332** shared descriptors, with zero location/type or complete descriptor-layout mismatches. Comparison ignores XML indentation, while retaining every reflected member value. The suite packages **1,401 unique SPIR-V modules** and their reflected metadata; each variant retains its own source/definitions/cache identity in the compressed catalog. Catalog SHA-256 is `c475072906c37b1dc3833e0a465e825d35cb867dc3eb650d296b6e3255f5e33d`. No installed HLSL is redistributed.

All eight artifact-library checks pass, including loading every variant with checked binary/metadata hashes and fresh reflection. They reject unknown variants, changed catalogs, DTDs/external entities, path traversal, edited installed content, mismatched game assemblies and corrupt modules. The 28 compiler checks pass after the final changes. Managed Debug/Release targets pass with zero warnings/errors. Actual installed Pulsar source compilation passes for all 64 source files: Legacy produces 270,848 bytes and Interim 273,408 bytes. Generated catalog availability reports Ready with zero observed frames; native vanilla integration and visual verification remain explicitly Not implemented. See `ShaderSuite.md` for the reproduction command, exclusions and compatibility repairs.

Real Legacy/net48 run `5283011b880e42669c8346efd027c4bc` loads the full catalog and reports **20,736/20,736** conversion Ready with **1,401** modules. Existing native menus and Display Cancel continue working, with screenshots delivered, **4,866** frames and **3,038,987** sprite draws, zero validation errors and exit **0**. The healthy startup journal is removed. A preceding run `ec32a5d2a4f644a58ec1de27054ca824` reached the same Ready status but was terminated by the test's total deadline after cold startup took approximately 140 seconds; it is not a clean-shutdown acceptance run. The harness now allows 240 seconds for startup in addition to its measured test duration. Both installed Pulsar local deployments match their Release DLL, manifest and all **2,836** packaged asset files.

Interim/net10 run `eca64e5705eb44f79abd3997bf1db6d6` delivers menu/Display Cancel captures and exits cleanly, but catalog verification correctly rejects its compatibility-rewritten loaded assembly. This is not catalog acceptance. Identity verification now uses the original installed `Bin64/VRage.Render11.dll` beside the game Content directory on both platforms, preserving the original hash check. The startup harness additionally requires conversion Ready whenever a catalog is packaged.

Corrected Interim run `27369c324e214a7780d2a53354167619` passes that catalog assertion, reports **20,736/20,736** conversion Ready and keeps vanilla pass integration Not implemented. Native menu and Display Cancel screenshots are delivered. It presents **3,519** frames and **2,040,574** sprite draws with zero validation errors, exits **0** and clears the startup journal. The final net10 plugin SHA-256 is `253C17262EFB8C9443FD9D13DDF9F6B29BB06B298D960F924E868425638CE4C9`.

Final Legacy run `ae1c3c4723e644e6ab9a80975a946585` exercises the same corrected installed-assembly identity path and passes the catalog Ready assertion. Menu/Display Cancel screenshots are delivered, with **3,430** frames and **1,821,930** sprite draws, zero validation errors, exit **0** and a removed startup journal. The final net48 plugin SHA-256 is `7AFB814C75F102B00EC4F974CCC8E1E3FFC8344AC909600C4CC3AFBD4F418AB0`. Both private game processes have ended. Full shader conversion is accepted for the recorded inventory; native vanilla pass execution and live Linux acceptance remain pending.

## Phase #1 stock GBuffer continuation

The independent native Standard/AlphaMasked material pass passes **30 GPU checks** on the NVIDIA GeForce RTX 5070 Ti with Vulkan 1.4 core and synchronization validation enabled. Evidence: `TestResults/GBufferGpuSmoke/result.json`, with **10 Standard frames / 11 draws**, **3 AlphaMasked frames / 3 draws** and **zero errors**. Readbacks verify stock material channels/LOD, encoded view normals/AO, DirectX constant layouts, projection/object transforms, separate batched dynamic offsets, reversed depth, 8x8 dither, alpha-red cutouts, resize/clear, mesh replacement/removal and invalid resources/readbacks. Both dither and alpha split retain **676 of 1,352** fixture pixels. These are independent offscreen fixtures, not game-world composition evidence.

All **1,401** authenticated modules pass driver-facing reflection-annotation preparation, idempotence, executable layout/interface/capability comparisons and pinned Vulkan 1.4 validation. Evidence: `TestResults/RuntimeShaderTests/result.json`. The two optional Google reflection declarations caused real device validation errors before preparation; they are now removed with only their non-executable annotations. Other extensions and capabilities remain requirements of their future passes.

Windows native Debug and Release each pass all **3 CTests**. Linux Debug and Release libraries cross-build without warnings; PE/ELF Release packaging has all **26 ABI exports** on both platforms. Managed Debug/Release build net48 and net10, and installed Pulsar source compilers accept **68 source files** on both runtimes. Existing interop passes **16 checks**, and the original real-content world smoke still reports **22 mesh draws**, zero validation errors and zero scene resources after unload (`TestResults/WorldGpuSmoke-StockExtension`). Linux execution and stock world lighting/composition remain pending.

The isolated Interim startup run `ee00829489164a64bb652dbabdee5169` passes native menu capture, Display Cancel and the new stock pipeline Ready assertion. Its private Vulkan session presents **3,536 frames**, **2,047,818 sprite draws**, zero validation errors and exits **0**. The catalog and Standard pipeline report Ready at zero stock game-world frames; broader stock pass integration explicitly remains pending.

Legacy run `e67e7b91a314457a98415394d00ca3d7` passes the same assertions, captures and controlled shutdown, presenting **3,524 frames** with **1,882,904 sprite draws**, zero validation errors and exit **0**. Both private game processes have ended with their startup journals removed. Deployed Legacy/Interim managed DLLs and Windows/Linux Release native assets match the final local builds by SHA-256. Original user profiles and worlds were not used by these startup fixtures.

## Production stock world, GPU deformation and scheduling

The production scene now selects forty installed stock material/depth pipelines and stock directional/point/spot lighting, then composites HDR color and reversed depth before billboard/HUD draws. Imported geometry includes source tangent handedness, material DDS maps, packed cube data and immutable skin weights. Generic/static groups use hardware instance streams. Characters remap/partition material geometry once into sixty-bone palettes; animated frames do not reupload vertices. Two fenced graphics slots own frame uniforms, instances, palettes, light lists and transient descriptor sets.

`Tests/WorldPassGpuTests` passes **61 checks**: **41 frames / 41 material draws / 43 instances / 6 skinned draws / 11 cube draws / 83 lighting passes**, with zero core/synchronization validation errors. It exercises all twenty main material variants and their four-cascade palette/instance depth replay, directional/point/spot lighting, copied frame ownership, replacement/removal inside an unsubmitted upload batch, minimize/resize/restore and complete world resource release. Four initial texture/mesh uploads use one asynchronous timeline batch; the complete test uses nine upload batches and zero outstanding-slot waits. These counters establish the tested fixture behavior, not a large-world performance benchmark.

The production importer/scene bridge (`TestResults/StockWorldScene/result.json`) verifies installed armor, astronaut and cubemap pixels: **12,099 armor / 1,059 astronaut / 11,990 point-light / 65,536 skybox changed pixels**. All scene resources are released after unload, with zero validation errors. The original independent Standard/AlphaMasked correctness pass still passes all thirty checks.

The shader supplement packages sixteen validated stages for eight combinations absent from stock precompile annotations. Its binary, metadata and definition hashes are checked before activation; startup invokes no compiler process. Runtime preparation again validates all **1,401** original catalog modules without changing execution/layout contracts. Native PE/ELF packages expose all **35 ABI-1 exports**. Windows Debug/Release each pass three CTests; Linux Debug/Release cross-build. Managed Debug/Release and installed Pulsar Legacy/Interim source compilation pass for the updated **72-source** plugin.

Live stock-world run `4591ea24dd6542d58bbd4c734d7b10f5` reaches the ready Creative fixture, captures moving astronaut/HUD/LCD/animation views, exercises in-world Display changes, unloads and exits orderly. It presents **10,074 frames**, reports zero validation errors and zero actors/instances/models/meshes after unload. The observer records no managed SharpDX D3D11 creation calls. A packaging verification run caught an outdated net48 build paired with the new supplemental metadata layout; the build was refreshed, metadata is addressed by its own hash, and selected shader/ABI assets now preflight before activation. The failed run is not acceptance evidence.

Refreshed Creative run `8379118d53634d5b8e817d4919d6ec2f` verifies the prepackaged supplement and early preflight with the production counters visible in Pulsar. It observes **6,462 stock world frames / 339,553 material draws / 2,922,484 instances / 86,014 skinned draws / 19,301 lighting passes**. **5,164 upload batches** require only **one outstanding-slot wait**; cumulative upload bytes are not resident memory. The astronaut travels **12.16 m**, six PNGs are delivered, and in-world Display Cancel/OK, small-grid deletion and scene unload complete. The final **10,085 presented frames** have zero validation errors and zero scene actors/instances/models/meshes after unload. The D3D11 observer remains ready before initialization and records zero managed creation attempts. Shader conversion remains Ready while observed stock world integration is Active; visual comparison remains separate.

Interim/CoreCLR 10.0.11 run `26bd10f935dc4ce79380ee115ad6ab88` initializes all forty material/depth pipelines and stock lighting from the packaged assets, presents **7,101 frames / 5,057,764 sprite draws**, captures native menu/Display views, verifies Cancel, exits **0** and clears the healthy journal. It reports zero validation errors. Both normal Pulsar deployment folders were refreshed from the final Release builds and packaged assets.

Stock lighting currently uses a neutral diffuse ambient cube, conservative point-light tile lists and unshadowed spotlights with a neutral reflector mask. Prefiltered specular probes/BRDF resources, full stock cascade filtering, GPU tile culling, advanced transparency and other visual systems remain explicit parity work. Native Linux execution remains unverified on this Windows host.

## Reproduction

Run from the repository in PowerShell, with the installed Bin64 and Pulsar directories substituted:

```powershell
dotnet build Vulkan.sln -c Debug -p:RunPostBuildEvent=Never
dotnet build Vulkan.sln -c Release
./scripts/build-native.ps1 -Configuration Release -Test -Deploy
./scripts/build-native.ps1 -CrossLinux -Configuration Release -Deploy
./scripts/build-linux-tools.ps1 -Deploy
python ./scripts/verify-native-assets.py

$env:VK_LAYER_PATH = "$PWD/Native/build/validation/Bin"
$env:VK_LAYER_ENABLES = 'VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT'
dotnet run --project Tests/BootstrapTests -c Release -- '<Bin64>/SpaceEngineers.exe'
dotnet run --project Tests/RenderProtocolTests -c Release
dotnet run --project Tests/InteropTests -c Release -- '<Bin64>'
dotnet run --project Tests/SceneContentSmoke -c Release -- '<Bin64>'
./ClientPlugin/Rendering/Content/Tests/Test-DdsReader.ps1
dotnet run --project Tests/WorldGpuSmoke -c Release -- '<Bin64>'
dotnet run --project Tests/ShaderCompilerTests -c Release -- 'Assets/Tools/win-x64' '<Content>/Shaders'
./scripts/build-shader-suite.ps1 -GameBin '<Bin64>' -Package
dotnet run --project Tests/ShaderLibraryTests -c Release -- 'Assets/Shaders/Vanilla' '<Content>/Shaders' '<Bin64>/VRage.Render11.dll'
dotnet run --project Tests/RuntimeShaderTests -c Release -- 'Assets/Shaders/Vanilla/Modules' 'Native/build/_deps/spirv_tools-build/tools/Release/spirv-val.exe' 'TestResults/RuntimeShaderTests'
dotnet run --project Tests/GBufferGpuSmoke -c Release -p:RunPostBuildEvent=Never -- '<Bin64>'
dotnet run --project Tests/PulsarSourceValidation -c Release -- "$PWD" '<Bin64>' '<Pulsar>'
./Tests/WindowsStartupHarness/Run-Isolated.ps1 -Bin64 '<Bin64>' -Pulsar '<Pulsar>'

./Tests/CreativeFixtureHarness/Run-Isolated.ps1 -Bin64 '<Bin64>' -Pulsar '<Pulsar>' -ObserveD3D11 -ValidationLayerPath "$PWD/Native/build/validation/Bin"
# Use the resulting marked initial snapshot for the matching DX11 run:
./Tests/CreativeFixtureHarness/Run-Isolated.ps1 -Bin64 '<Bin64>' -Pulsar '<Pulsar>' -Backend Dx11 -ObserveD3D11 -LoadFixtureWorld '<marked initial snapshot>'
```

The message registry inventories all **147** kinds. Source-backed handler presence, frame observations and visual verification are distinct. Effects and partial semantics remain visible; no empty handler or baseline no-op establishes a completed visual system.

## Phase #2 asteroid evidence (2026-10-05)

Windows RTX 5070 Ti, loader 1.4.341/device 1.4.351, game 1.210.014:

- `TestResults/VoxelGpuTests/result.json`: **36 checks**, nine frames, eight stock voxel draws, four upload batches, zero core/synchronization validation errors. Tests include mixed BCn/RGBA array normalization, stock empty-channel defaults, alpha/sRGB retention, invalid mip rejection and handle-independent mesh accounting.
- `TestResults/WorldPassGpuTests/result.json`: **61 checks**, zero validation errors after adding four voxel pipelines. Unused vertex-output interface warnings remain distinct from errors.
- `voxel-native-debug-final.log` / `voxel-native-release-final.log`: Windows Debug/Release, all three native CTests pass in each. `voxel-linux-debug-final.log` / `voxel-linux-final.log`: Debug/Release ELF cross-builds pass; no Linux runtime tests were run.
- `voxel-managed-debug-final.log` / `voxel-managed-release-final.log`: both managed targets build. `voxel-pulsar-final.log`: installed Pulsar parses the manifest and compiles all 77 plugin source files for Legacy/CLR and Interim/CoreCLR. `voxel-native-assets-final.log`: both x64 PE/ELF libraries expose all 40 required ABI exports. Final deployment hashes are in `Native-FinalAssets.json`.
- `CreativeFixture/979edbda0edb4f71989a9807c99ce3c1`: initial completed asteroid run; 11,881 observed voxel frames, 301,777 draws, 66 mesh updates, zero validation errors and zero voxel meshes/arrays/groups/resident bytes after unload. The mined hole persisted across saved-storage reload; the initial camera showed an unlit silhouette.
- `CreativeFixture/e3ec7277bc9b4b8a9dbdc318017bd2ae`: completed sun-facing run; 9,847 voxel frames, 254,835 draws, 77 mesh updates, zero validation errors and zero voxel residency after unload. Actual game clipmaps became ready, near/middle/far camera changes drove replacement meshes, stock mining changed storage and a saved `.vx2` recreated the actor. The before/after captures show textured surface and a newly opened hole; reload preserves that hole. All fixture completion/unload/disposal markers exist. The SharpDX observer was ready before initialization and recorded zero device creation attempts; its scope excludes native overlays.

Failed development runs are retained as diagnostics, not acceptance: mixed DDS dimensions/mips first exposed incompatible raw arrays, then intentionally empty stock texture paths exposed missing default patterns. GPU normalization and exact stock defaults addressed those failures. The private EmptyWorld scenario also supplied an undefined sun vector; the harness now assigns a finite direction before sun-facing views. `aa438d25217e4ed5becf262f190472c5` is the failed camera experiment and is excluded.

Saved-storage reload is not full-world restart acceptance. Timed LOD fades, higher quality atlas tiers, broad mod/material parity, full visual parity and live Linux remain pending. See `Voxels.md` for ownership and memory-budget scope.

Matching DX11 comparison `CreativeFixture/b879bee78ac9458895d776ca2a20f477` loaded the marked initial snapshot from the sun-facing Vulkan run and completed the same stock mining, stored-voxel reload, in-world Display checks and world unload. Before/after/reload captures were reviewed: corresponding asteroid silhouette, triplanar surface placement and the same cut opening are present. Vulkan's fixed-exposure surface is brighter; skybox orientation/postprocessing also differ. This establishes controlled geometry/mining correspondence, not complete material/lighting/sky parity. The earlier DX11 attempt `0ed6ca17fa964c4d90514af662430cb3` was stopped after no startup progress; the retry reached the game after a long startup wait. The retry ran without the D3D11 observer. Both comparison game processes have ended.

`TestResults/VoxelCaptureComparison.json` records only within-backend change in asteroid region `(200,100)-(445,355)`: mean RGB difference before/after mining is 16.165 Vulkan / 13.649 DX11, versus 0.474 / 0.015 after mining versus storage reload. These values support persistence, not cross-backend pixel parity. Near/middle/far requests in these historical runs were followed immediately by camera changes; their image labels are not exact camera evidence. Actual controller updates and counter history establish LOD activity. The harness now holds each camera for another half second after requesting its capture and rejects nonfinite cameras; that test-only scheduling refinement compiles and awaits its next live run.

## Phase #3 planet environments — 2026-10-05

The source-backed environment extension integrates nine authenticated stock stages: optical-depth LUT compute, HQ main-view atmosphere, cloud VS/PS, foliage VS and grass/rock GS/PS. Planet terrain retains the original clipmap/mesher and supplies stock distant-spherization constants. Infinite reversed main depth and far-projection voxel visibility preserve orbital rendering. Shared material pages replaced triple-specific duplication; visible sets select a 512/256/128/64-pixel tier within a 512 MiB normalized-array working budget. Source DDS, foliage, staging and deferred retirement are separate.

Managed Debug/Release builds pass net48/net10 with zero warnings/errors. Installed Pulsar source compilation passes all 81 sources on Legacy (382,976 assembly bytes) and Interim (385,536 bytes). Both final local deployments match their Release DLL/manifest and all 2881 asset files (`TestResults/PlanetDeployment.json`). Native Windows Debug/Release builds each pass all three CTests; Linux Debug/Release cross-builds pass. PE/ELF packaging inspection authenticates all **45 ABI-1 exports** on both platforms. Eight required feature bits (0xC3F), including geometryShader and shaderStorageImageExtendedFormats, are queried and explicitly enabled; mock preflight rejects each missing bit and accepts optional-feature absence. Native CTest availability is distinct from validation-enabled GPU/game evidence. Live Linux runtime/headless/X11/Wayland acceptance remains pending.

`Tests/EnvironmentGpuTests` passes **35 checks**, with stock sky scattering, cached/recomputed LUTs, cloud blending/depth, fog, grass/pebble geometry, wind/time, alpha cutouts, persistent deterministic CPU point distribution, managed atmosphere enable/disable and LUT cleanup. `Tests/VoxelGpuTests` passes **42 checks**, adding actual rasterized distant spherization, copied foliage definitions and a shared 22-material page that selects 256-pixel arrays within budget. Both have **zero core/synchronization validation errors**. `WorldPassGpuTests` remains **61 passing checks** with zero errors (unused vertex-output warnings remain); bootstrap **36** and render protocol **17** also pass. Compilation and controlled GPU checks do not imply full visual parity.

Release-native Windows Creative planet run **30c8ac126b3f46d2acbc440301d0c58b** completed the deterministic 19-km EarthLike orbit/approach/surface fixture, real weather fog overrides, an 8-metre mining cut, save, atmosphere-height change, in-world Display transactions and unload. All six planet PNGs were delivered and reviewed. Final evidence reports **12,284 submitted/presented frames**, **2,532 voxel frames / 1,613,372 voxel draws / 409 mesh updates**, **2,534 atmosphere draws / 4,463 cloud draws / 4 LUT dispatches**, and **176,535 generated foliage points / 70,495 foliage draws / 75,452,833 submitted points**. Core/synchronization validation reports **zero errors**. After unload, actors, native meshes, voxel arrays/material groups/resident bytes, atmospheres/clouds and LUTs are all zero; UI/font textures remain resident by design. The healthy session journal is absent. The D3D11 observer was ready before render initialization and observed **zero managed SharpDX native device creation attempts**; native overlays/other libraries are outside its scope.

That live run used managed SHA-256 `75DE6E239503E4790CA22D3769D77C3A89867033BACA52832C98902E83D9DAEE` and Release native SHA-256 `475E906B0BA70A198E57456AAC92EE7233A7803CACCF7B52B83874C34D849A51`. Subsequent minor render-ID cleanup, foliage rotation-cache invalidation, atmosphere toggle and independent-cloud sentinel refinements pass final builds/source compilation and the GPU suites; the earlier live run does not establish their live verification. Final managed fingerprints are retained in `TestResults/PlanetAcceptance.json`.

Matching **DX11 run c96f0263ddca4924989c41988565de56** completed the same freshly generated seeded planet fixture, fog/mining/settings stages, Display checks and unload. All six held planet camera coordinates match exactly. Reviewed captures show corresponding planet silhouette, terrain/tree placement, grass and the same mined opening. Fog changes both backends; the atmosphere-settings capture and native LUT invalidation evidence are retained. **Vulkan terrain, clouds and sky are visibly washed out relative to DX11**, and grass coverage/quality differs. The current lighting/fixed exposure, atmospheric probes, quality paths and later postprocessing need visual parity work; no pixel-equivalence claim is made.

Failed development run `b37e00714c8b461ebf6ef24682dee763` exposed triple-specific atlas duplication exceeding the visible budget during surface approach. It is retained as failure evidence; shared pages and adaptive tiers address it. Earlier successful Debug-native run `7da4ee489832427d876df3293cfc1956` also completed the six-stage planet fixture with zero validation errors; Release-native evidence above is the recorded acceptance run.

The **147-message registry now contains 66 handlers, nine baseline no-ops, eight outbound responses and 64 Pending entries**. Partial planet/LOD/graphics/postprocess settings remain Pending, and no empty handler is counted as a visual system. Precipitation awaits Phase #4 GPU particles. Atmospheric probes, adaptive exposure, atmosphere quality/MSAA, timed voxel crossfades, user quality mapping, broad mod/multiple-planet acceptance, saved-planet/full-world reload and live Linux acceptance remain open. `Docs/Planets.md`, `ShaderPassCoverage.json` and `TestResults/PlanetAcceptance.json` preserve this scope.

## Phase #4 transparency and particles — 2026-10-05

The native backend now integrates stock glass and dedicated Holo materials, five geometry streams each, ten depth/normal partners, weighted OIT resolve, 32 billboard pairs, five decal material roles and ten GPU-particle stages. Fourteen glass/Holo combinations join the eight world combinations in a **44-stage authenticated supplement**. The complete installed catalog remains **20736 validated variants / 1401 modules**; all catalog records load with checked source/assembly/module/layout hashes. All 1401 driver-facing modules validate for Vulkan 1.4 after reflection-annotation removal and vertex descriptor relocation; the relocation test confirms only binding operands change. No runtime shader compiler is needed.

Managed Debug/Release net48/net10 builds pass. Pulsar source compilation validates the manifest/runtime/platform gates and all **92 sources**, producing Legacy **442880 bytes** and Interim **445440 bytes**. Native Windows Debug/Release each pass all three CTests; Linux Debug/Release cross-builds pass. Packaging validates x64 PE/ELF and all **56 ABI-1 exports**. The required mask is **0x3C3F**, adding explicitly queried/enabled independent blending and robust buffer access. Mock device preflight rejects each required feature's absence; optional features remain optional. A final startup export guard rejects a missing particle export before activation; this later guard has unit/source/build evidence separate from the game snapshot below.

`TransparencyGpuTests` passes **149 checks** with zero core/synchronization validation errors: actual stock glass and hologram pixels, rigid/generic agreement, OIT order independence, opaque depth occlusion, resize, all 32 billboard combinations, BC4 channel replication, decal roles/fade/glass layers, asynchronous flare visibility, GPU emission/simulation/indirect pixels, expiry, slot reuse and reset. `ParticleBridgeTests` passes **10 checks** for complete/missing native exports, valid/changed installed particle hook IL, source flare curves, exact-type API-neutral particle lights and copied decal ownership. Regression suites remain world **61**, voxel **42**, environment **35**, bootstrap **36** and render protocol **17**, with zero GPU validation errors. Stock shader interface-output warnings remain distinct from errors.

Release-native capture run **a8181057d81646788597e54f6a1fe0e0** completed the Phase #4 private Creative fixture, Display transactions, five transparency/effect PNGs, particle expiry, decal removal and world unload. Recorded totals: **49128 glass draws**, **12733 OIT resolves**, **12115 decal draws**, **33366 glass-layer draws**, **4423 flare depth queries / 8834 flare billboards**, **7867 GPU-particle frames / 19202 dispatches / 7867 indirect draws**. Completed-slot history observed up to **1205 alive particles**, then **0 alive / 409600 dead / zero indirect indices**. Final actors/instances/models and native meshes are zero. Validation was enabled and reported **zero core/synchronization errors**. The SharpDX observer was ready before initialization and observed **zero managed native device creation attempts**; overlays and other libraries are outside its scope.

Four native RenderDoc captures were delivered, including electrical-particle and rain stages. The electrical frame's converted command trace contains **563 vkCmdDrawIndexed**, **266 vkCmdDraw**, **4 vkCmdDispatch**, **one vkCmdDispatchIndirect**, **one vkCmdDrawIndexedIndirect**, **17 dynamic rendering scopes** and **one vkQueueSubmit2**. `TestResults/TransparencyNativeCommands.json` records captured command chunks, not replay or shader-level pixel-equivalence verification. Snapshot managed SHA-256 is `4B3B470DA3B0C88B13C3AC44674B154A7B7690BB1B19B50C5F37C3948B425FE4`, native SHA-256 `827F1D3850285067E3B9536A4FC61E9D5053D646A1B50D1603E76CCB6D9F27DC`. This run predates the dedicated Holo extension; that extension has subsequent GPU/build/source evidence and a separate final Creative run.

Matching **DX11 comparison 5e63d58eab9b4662ad878ce457429f7e** completed the same window/decal/electrical/rain/snow fixture, Display transactions and world unload. All five capture-request camera coordinates match. Reviewed captures show corresponding window/grid placement and glass silhouettes; the electrical effect is visible in Vulkan. Weather captures are sparse on both backends and do not establish precipitation pixel parity. Vulkan glass reflections, sky/lighting and LCD composition differ from DX11. The probe/BRDF/fixed-exposure and later postprocessing dependencies remain visible; complete glass/decal/particle/flare visual parity is not claimed. DX11 Legacy uses Pulsar's forced exit and has exit/unload markers instead of a harness-disposal marker. Vulkan retains graceful disposal evidence.

Failed development run **648402e1286846fc8d8f7be165cb59c0** correctly recovered to DX11 when cross-runtime floating-point formatting produced different particle-light IL fingerprints. Exact IEEE-bit operands resolve the mismatch while preserving the original startup-hook fingerprint. Earlier successful Debug run **93d3ef65a7804af38b68c7a6220f469f** completed electrical/weather emission and cleanup, but immediate camera changes made its first captures unsuitable for matching-view comparison. Those runs are retained separately, and are not the final comparison evidence.

The source-backed **147-message registry contains 76 handlers, nine baseline no-ops, eight outbound responses and 54 pending entries**. Partial settings stay pending. Complex glass ordering, exact vanilla flare query scheduling/smoothing, probe reflections, particle lighting/collision/quality, weather placement/quality, LDR/PostPP/custom-projection billboards, content mods, live Interim and native Linux remain open visual/runtime acceptance work. Implementation contracts are in `Transparency.md`; the artifact verifier and `TestResults/TransparencyAcceptance.json` keep counters, markers, immutable run hashes and scope separate from manual visual review.

Final dedicated-Holo Release run **506ffa3bf82f42e385c76b51445e4d0a** also completed the held Phase #4 fixture, Display checks, expiry and world unload with **zero core/synchronization errors** and **zero observed managed D3D11 device attempts**. It recorded **55761 glass draws / 14121 OIT resolves / 13911 decal draws / 38684 glass-layer draws**, **5352 flare queries / 10692 flare billboards**, and **8596 particle frames / 20936 dispatches / 8596 indirect draws**, with **1251 peak observed alive**, then **0 alive / 409600 dead**. `TestResults/TransparencyFinalAcceptance.json` verifies all five matched capture-camera requests, PNG delivery and cleanup. Managed SHA-256 `2D3A22FDC9B549E6483E2E54EC3FC6ECDC820D154F0961E3BB8933FE5F0A8C5C`, Release native `6E6FDDCFCB43553D1B8DDDA0A04E14B3F75FC406C29990978B02A622663CADEF`. Its startup initialized all glass/Holo streams; actual dedicated Holo pixels are verified by the GPU fixture rather than an in-game Holo asset. The later export guard has separate unit/source/build validation. Final deployments and their full asset matches are recorded in `TestResults/TransparencyDeployment.json`; live Interim/Linux and the documented visual gaps remain pending.


## Phase #5: environment probes and postprocessing (2026-10-05)

The authenticated catalog remains **20,736 Vulkan 1.4-validated variants / 1,401 unique SPIR-V modules**. Production source now selects **316 stock catalog variants**, plus **128 supplemental material/forward/highlight stages**. These selection counts are not full-suite visual acceptance. The source-backed 147-message registry now reports **84 handlers, nine baseline no-ops, eight outbound responses and 46 pending entries**; partial settings remain pending.

`PostprocessGpuTests` passes **174 checks** with zero core/synchronization validation errors: actual exposure/bloom/tone/FXAA/chromatic/AO output; every HBAO and highlight blur permutation; fractional highlight radius rounding; eight-cascade quality/blur; spotlight cookies/depth/exclusions; completed visibility; independent DRS/output dimensions and timestamps; sustained overload/recovery/history-wrap/CPU-bubble heuristic behavior; LDR/PostPP/custom-projection pixels. `ProbeGpuTests` passes **98 checks** with zero errors: installed RG16F BRDF channels, near/far geometry, six-face publication, all GGX mips, replacement/resolution reset, atmosphere output and timeout/blend behavior. Results remain in `TestResults/{PostprocessGpuTests,ProbeGpuTests}/result.json`.

Regression checks also pass for world passes, transparency, voxels, environment and particle bridge. Windows native Debug/Release pass all three ABI/GPU/HWND CTests. Managed Debug/Release targets and installed Pulsar source compilation for Legacy/CLR and Interim/CoreCLR pass. Linux Debug/Release libraries cross-compile; the PE/ELF verifier authenticates all **80 ABI exports** and packaged Linux tools. Live Interim/Linux/VR acceptance remains pending. Logs use the `TestResults/phase5-final-*` prefix.

The first successful Release-native Creative run **98c7817435464970a04247354ec998f9** completed menu/world Display transactions, highlights, HUD/LCD/animation captures, walking, save and unload. It observed **5,954 submitted/presented frames**, **1,568 probe faces / 28,188 GGX passes**, **2,338 exposure/histogram/tone passes**, **21,042 bloom passes**, **51,436 HBAO passes**, **255,310 spot depth draws**, **28,848 completed box queries**, and **zero core/synchronization validation errors and zero observed managed SharpDX D3D11 device attempts**. SSAO in that run remained zero because the game's per-frame sector settings overwrote a one-shot fixture message; the corrected fixture persists the sector settings and has separate final evidence. Managed SHA-256 `38C93A4CA598469968D3502DE518A1BA971931B8E096E2BD76EDA85DB34F4840`; native `41EE57A91543C2B89577D9674DA5A3D3F46C132107F3E5330E55DB31EA8E5E0C`.

Earlier failed development runs are retained and excluded from acceptance. Loading supplied an unset/nonfinite sun vector; the renderer now guards environment direction and invalid camera projections before fitting cascades. Core validation also caught unmatched lit LDR varyings and an overly broad mutable sRGB view usage; both were corrected before the passing fixture results.

Full cross-backend visual parity is not established. Usage-based cascade updates, small-object pruning/full spatial hierarchy, stock cascade extrusion details, GPU tiled light culling beyond nearest-64 lights, finer probe filtering cadence, broad-world performance, native stereo and external temporal/vendor upscalers remain further work. Native media/audio, advanced capture/debug/profiling and complete graphics settings are Phase #6.

The pre-skybox-correction managed/native Release run **8d65b68a5c654e25bd3cc0749a5b0f08** completed the corrected SSAO/HBAO fixture and graceful unload with zero validation errors and zero observed managed D3D11 attempts. It recorded **423 SSAO passes / 38,283 HBAO passes**, **1,814 histogram/exposure/tone/CSM passes**, **16,326 bloom passes**, **1,469 probe faces / 26,352 GGX passes**, **195,795 spot depth draws**, and **21,516 completed box queries**. Dynamic actors invalidate hidden results conservatively; this fixture reports zero scene culls even though hidden GPU results occur. Static hidden/front/near behavior is independently verified by the GPU fixture. `TestResults/PostprocessingAcceptance.json` verifies completion markers, PNG dimensions, counters, asset hashes, Display tests, D3D11 observation and unload.

Two RenderDoc captures were delivered. The second frame contains **188 Vulkan dynamic-rendering passes**, **1,017 indexed draws**, **473 draws**, **four compute dispatches**, **18 occlusion queries**, **two timestamp writes**, and **one synchronization2 queue submission**. `TestResults/PostprocessingNativeCommands.json` records actual captured command chunks; this is not replay or shader-level visual parity acceptance. That captured managed SHA-256 is `FB4ED85C3EF6178FAC394F4355B7AD399EA68AC5F2512CD1A9FE80DDB9887DCC`; native `2C90BD76FAEDF01F20A6D6D9BCCEB895A2E3EE985EF3AEB834B1DEE27BC17948`. `TestResults/PostprocessingDeployment.json` authenticates **3,037 matching packaged files** in each local Legacy/net48 and Interim/net10 deployment.

The held DX11 comparison run **88ef330f07c247f5b787a57740f07e76** completed the same fixture and both Phase #5 capture requests. Geometry/HUD/LCD placement are recognizable, but world/LCD brightness differs. The initial skybox mismatch was traced to vanilla's exceptional background matrix storage under the Vulkan shader build's `-Zpr` convention. A colored-cubemap regression failed before the correction and passes for both rotation directions afterward; `WorldPassGpuTests` now reports **63 checks**, with zero validation errors. Probe regressions remain **98 passing checks**. The final corrected source/deployment has separate live evidence below. Full visual parity remains pending.

Final corrected Creative run **74c1d1d8494b498bb2c67bb8903e5f77** completed Display transactions, all eight captures, world save/unload and graceful disposal with **zero Vulkan core/synchronization errors and zero observed managed D3D11 device attempts**. It recorded **519 SSAO / 52,085 HBAO passes**, **2,449 exposure/histogram/tone/CSM frames**, **22,041 bloom passes**, **1,590 probe faces / 28,620 GGX passes**, and **2,449 completed timestamp samples**. Both Phase #5 camera requests match the DX11 fixture. Manual review confirms the skybox orientation correction and recognizable geometry/HUD/LCD placement; world/LCD brightness still differs. `PostprocessingAcceptance.json` is the final fixture receipt. Managed SHA-256 `2CFC3907082C28B939E397E0FBDAB6B1665751DAC2317839826BE19C86FB1D8A`; native `2C90BD76FAEDF01F20A6D6D9BCCEB895A2E3EE985EF3AEB834B1DEE27BC17948`. Full visual parity and the culling/cadence/host limits above remain open.


## DotNetCompat compatibility gate correction (2026-10-05)

The installed Pulsar Interim DotNetCompat DLL references `VRage.Render11` but declares its renderer-independent compatibility patches in `Shared.Patches.ImageProcessing` and `Shared.Patches.Serialization`. The previous exemption mistakenly expected `ClientPlugin.Patches`, so a valid required runtime core was reported as a graphics conflict before Vulkan preflight. The contract now checks the actual shared patch types, the constant `ClientPlugin.Plugin.Name`, the preloader and the exact current/legacy metadata identities. It does not exempt arbitrary Render11 consumers.

Bootstrap tests reproduce the old failure against the installed cached DLL and pass the corrected full inventory gate. They also verify unrelated metadata, missing/wrong patch namespaces and a separate Render11 consumer still fail. **43 bootstrap checks pass** with the installed game and compatibility core. Managed Debug/Release and both installed Pulsar source compilers pass; Release assemblies are deployed to local Legacy/net48 and Interim/net10 folders with matching hashes recorded in `TestResults/DotNetCompatFix.json`. A game restart is required to load the updated assembly; no running process was modified or restarted.

## Native media implementation — 2026-10-14

The five video messages and both GUI state queries now use a private libmpv
0.41.0 / FFmpeg 8.0.1 software runtime. Windows and Linux packages include their
loader closure, build receipts, source hashes and license notices. Package
verification passes for both x64 architectures and the Linux glibc 2.34
baseline. The Linux library and media test executables cross-build; Linux
runtime execution has not occurred on this Windows-only host. The media CI
recipe builds the locked packages and exercises the generated WMV fixture in
a Linux container; that workflow has not been submitted or executed here.

Release net48/net10 builds pass. **34 production protocol/geometry/sprite
checks pass**, covering asynchronous loading, pooled ownership, skipped and
retained updates, volume during opening, replacement/early close, EOF,
terminal failure and shutdown, all fit modes for wide/tall media, channel
tint, clipping, scaling, IgnoreBounds, ordinary-sprite order and target
batches. Windows native CTest has **15 passes and one unrelated
`gpu_opaque_reference` skip**. The media GPU fixture alternates 100 streamed
BGRA frames, checks actual readback channels and stable image count, and
checks dimensions/format replacement, render-target resize and resource
removal with submissions in flight under synchronization validation.

The Windows bundled runtime test passes with the generated 160x96 WMV/audio
fixture: **26 observed frames**, natural EOF, volume changes, opaque alpha,
top-down orientation, channels, a retained buffer protected while newer
frames publish, 20 close/replacement operations, and asynchronous missing-file
failure. The generated fixture is owned test data; installed game videos are
not redistributed. `Native/build-media/final-native-fixture.log` and
`final-gpu-media-tests.log` retain these results.

Interim menu run **4cb68552389243adae52adb03399b9d1** passed the 600-second
overall soak with **34,661 observed frames**, **0.9968 source-cadence ratio**,
**32,859 us maximum reported A/V offset**, **571 real audio samples**,
**-2,260,992 private-byte delta after warmup**, and **one texture of variation**.
It exited 0, disposed the harness/renderer, cleared its private startup
journal, and reported **zero Vulkan core/synchronization errors**. Its source
CSV establishes about 594 seconds of actual menu observation, rather than a
full 600-second menu-only interval. The final menu-only gate is recorded
separately below. This launcher initially disabled logos; this run proves
menu playback, not KSH intro completion.

Legacy natural-intro run **54d08bea4cef47bcb9de9cedd94de4fc** passed 150 seconds
with the stock KSH intro chain explicitly restored in the isolated harness.
`KSH.wmv` progressed through its 20.483-second duration, the screen's Closed
event reported **Cancelled=False**, and background videos resumed. Results:
**8,230 observed frames**, **1.0002 measured cadence ratio** (sampling jitter),
**9,855 us maximum reported A/V offset**, **134 real audio samples**, zero
Vulkan validation errors, exit 0 and cleared startup journal. Immutable
managed/native/runtime hashes and per-player counters are authenticated by
each run's `Reports/media-receipt.json` using `scripts/verify-media-run.py`.

Failed and superseded runs remain separate evidence. Scalar conversion run
`d7f1abd168f14edb892dcd8ce519a6a7` failed the 100-ms A/V gate at 141,640 us.
Runs `e789788d2e8b4175a8d44159c4390122` and
`eeea6040e2444c8e989e8a89ae249c37` exposed undefined ASF average-rate metadata
and an unusable 1,000-Hz declared timestamp grid; packet timing now measures
the affected background at approximately 60 fps. The latter run was stopped
before acceptance. Run `fc93740c73f7419f88a5487d4770c60a` ended with code -1
during a Legacy display transaction and has no disposal or acceptance marker;
its root `timeout.txt` confirms harness timeout and it is excluded from acceptance.
Interim reproduction `23fb301dfe7b47caa90c8b9136e6c45b` was stopped after
`Native/build-media/resize-stall-stacks.txt` located the main thread in the
test harness's `DismissRestartPrompts` loop, while the render thread continued
presenting. Deferred removal kept returning the same closed dialog. Closing
a snapshot and filtering closed confirmation dialogs fixes that harness bug;
subsequent live resolution checks pass. Enabling the stock
intro in the harness also corrected the earlier mistaken assumption that
menu-only footage established KSH behavior.

Software-output owner CPU and upload CPU counters are observations, not total
FFmpeg filter cost or GPU transfer duration. The upload label measures elapsed
CPU-side call time, including any staging/scheduler wait. In the first passing Interim
soak, sampled per-player totals cover 32,046 frames and report approximately
**2,123 us output-owner CPU/frame**, **1,248 us upload CPU/frame**, and **128
drops**; periodic reports omit some player tails. The CPU-only probe additionally
records whole-process CPU cost in `TestResults/MediaConversionFinal.json`.
No acoustic A/V measurement or audible fade-fidelity assertion is made.

Cross-platform runtime parity remains open until live Linux video/audio,
looping, minimize/restore and orderly shutdown pass. Matched DX11 media
timestamps/pixels, physical skip-input delivery, audible fade fidelity and
GPU-specific upload timing also need separate evidence. Implementation,
threading, source/packaging and repeatable checks are in `NativeMedia.md`.

Final Interim run **05884f7f95f3470390bf928e3233bbb1** passed **630 seconds**,
including **614.95 seconds of continuous menu observation after KSH**. The
observer invoked the stock Canceling action after three seconds of KSH; the
screen reported **Cancelled=True**, its video ID became invalid, and a new
menu ID progressed. Actual Display callbacks rejected, accepted and restored
the resolution during playback. Results: **36,362 observed frames**, **0.9976
source-cadence ratio**, **55,183 us maximum reported A/V offset**, **601 real
audio samples**, **-651,460,608 private-byte delta after warmup**, and **one
texture of variation**. Negative memory growth reflects managed/cache cleanup;
it is not a per-player allocation measurement. Validation reported zero errors;
the process exited 0 and cleared its startup journal. Managed SHA-256
`39030F290D93457B1D3DF18EA753C885F821DA453C15BD1970E64C7BDECF43FC`, native
`93CEC18650318732A1333D684BDC487E42AC90F003AFDBE7A5BC98AB33632944`, runtime
manifest `E3B0489DBE186D16E297A0C7EAE30C97A22AB09A094FD31BDA153E77B90D7EA8`.

Final Legacy run **e054b9369d0e4e6ab3a9923c4c122e59** passed the stock KSH
natural-completion chain and the same corrected Display transaction sequence
in **150 seconds**. It observed **8,219 frames**, **1.0001 cadence ratio**,
**10,229 us maximum reported A/V offset**, **134 real audio samples**, no texture
count variation after warmup, zero validation errors, exit 0 and a cleared
startup journal. Both final receipts authenticate exact snapshots. This host
uses an **NVIDIA GeForce RTX 5070 Ti**, Vulkan device API **1.4.351**.

The additional decoder-to-GPU fixture passes **30 actual decoded WMV frames**,
changing readback pixels, top-down orientation and opaque GPU alpha with zero
validation errors. It uses the same native media publication and streaming
upload APIs as production, rather than treating synthetic texture colors as
decoder integration proof. `Native/build-media/final-decoded-gpu.log` records
the result; CMake registers `media_decoded_gpu` when the runtime and generated
fixture paths are provided. Its Linux executable cross-builds, but execution
still requires a Linux GPU host.

## Main-menu Keen logo palette decoding, 2026-10-16

The main menu's `MyGuiConstants.TEXTURE_KEEN_LOGO` points to
`Textures/GUI/KeenLogo.dds`, a 512x256 legacy P8 image with ten mip levels.
The reader previously interpreted its palette and indices as uncompressed
channel data, producing opaque black. The stock DDSHelper consumes the
1024-byte RGBA palette once, expands each index, then the GUI texture path
premultiplies the expanded pixels. The Vulkan reader now follows that order.
The indexed-format contract is also documented in
[Microsoft DirectXTex](https://github.com/microsoft/DirectXTex/blob/main/DirectXTex/DirectXTexDDS.cpp).

`SpritePacketTests` reproduced the failure before the fix and now passes
**51 checks**, including byte-for-byte expansion of every installed logo mip,
GUI/world cache separation, stock alpha preprocessing, the main sprite packet
and truncated-palette rejection. `SpriteGpuTests` renders the installed asset
through the production cache and sprite path: all **131,072 pixels** agree with
an independent palette/preprocessing/blend reference within **one byte value**.
The fixture includes 81,260 transparent, 17,642 opaque and 32,170 partial-alpha
pixels. Existing font/base/mip-two and DXT4 checks also pass, with zero
core/synchronization validation errors. Evidence: `TestResults/KeenLogoGpu`.
Set `VK_LAYER_PATH` to `Native/build/validation/Bin` for the GPU test on this host.
Release net48 and net10 builds pass.

The isolated Interim startup run
`TestResults/WindowsStartup/05170408cb3f4e35866f166f60007d70` captures the
actual main menu with the logo visible at the upper right (`Reports/menu-native.png`).
The older Legacy menu capture in run `e054b9369d0e4e6ab3a9923c4c122e59`
shows the opaque black rectangle at that location; these use the same menu draw
path but different launcher runtimes and background-video frames. The fixed
Interim run completed its Display draft/cancel sequence, exited 0 and reported
zero validation errors on the RTX 5070 Ti. Linux live verification remains separate.

## Hardware ray sun visibility, 2026-10-15

The repaired pass supplies opaque sun occlusion to stock directional lighting.
`Tests/RayShadowGpuTests` passes 116 checks on the RTX 5070 Ti, including four
rotations, rigid/generic streams, actual receiver shadows, exact unblocked pixels,
over-budget native fallback, disabled shadows, both pending frame slots and clean
cleanup. Core/synchronization validation reports zero errors. The existing world
GPU suite passes 471 checks. An isolated Pertam first-person full turn and reverse
return produced 49 clean captures with SE-RT and Hardware Acceleration enabled,
678 BLAS builds, 330 ray dispatches, 344 budget refusals and zero validation errors.
Evidence is under TestResults/RayShadowGpuTests and the ScenePerformance fixture;
see Docs/HardwareRayShadows.md for scope. Native fallback and basic shadow behavior
are accepted here; this does not accept full hardware GI, reflections or software
RT reconstruction parity.

## GPU frame loss and retained-spot corruption, 2026-11-01

Two independent defects were fixed before continuing GPU-path optimization.

- A topology publication or scene clear could destroy GPU inputs between
  `QueueWorld` and `BeginFrame`. Both now enter through the scene wrapper and
  drain the queued/open/recording frame before replacing its tables. The GPU
  timeline wait still protects resource destruction. Synchronous recording
  also applies the queued inputs in `end_frame`, as the worker does.
- The cull shader's stage 7 removes unchanged conditional spotlight groups
  before the prefix scan, giving them no reference allocation. Stage 2 still
  scattered those groups, overwriting references allocated to other views or
  parts. It now skips the same retained views. This explains why valid actor
  snapshots and clean Vulkan validation could coexist with missing geometry.

`GpuSceneLiveTests --staged-publication-only` forces publication and managed
scene clearing between QueueWorld and BeginFrame. The original DLL publishes
prematurely and changes 1,200 output pixel bytes. The fixed path passes 26
checks: actual GPU ownership, both slots, synchronous/worker recording, exact
pixels and safe clear. All live GPU policy flags also pass this fixture.

`GpuOpaqueStockRaster --conditional-spot-only` tests the first unchanged
spotlight frame on a fresh slot. The original shader passes shadow-depth and
main-color checks but fails the unallocated-reference canary. The fixed shader
passes all 25 checks, both with ordinary policies and with role streams/view
masks enabled. The 180-check live GPU scene suite and three native opaque
CTests pass with zero core/synchronization validation errors. Existing unused
fragment-output warnings remain. The broader stock raster suite has a separate
OLD-0 pixel mismatch before this fixture, also observed on the original shader;
it is not counted as passing.

Final 1920x1080 Pertam runs with the temporary capture probes removed:

- Fullscreen: `Vulkan-b2f6d66a5b584f6dafd8d5b9a6e3d53a`, 4,197 sampled frames,
  first screenshot plus eight burst captures, geometry present throughout.
- Windowed: `Vulkan-89703b2ca24948ce92b483ddf4ea2a35`, 3,987 sampled frames,
  first screenshot plus seven burst captures, geometry present throughout.

Both runs have no missed-frame, discarded-publication or overwritten-latch
messages and exit cleanly. Pre-shader-fix windowed captures `Vulkan-7dd12...`
and `Vulkan-aab714...` demonstrated missing geometry despite clean counters.
Those images are retained; counter-only acceptance was rejected. Sparse burst
captures do not prove every presented frame, while the focused reference
canary deterministically proves the shader allocation violation is fixed.

Evidence is in `TestResults/conditional-spot-focused-before.log`,
`conditional-spot-focused-after.log`, `conditional-spot-focused-after-policies.log`,
`conditional-spot-live-suite.log`, `conditional-spot-ctest.log`, the staged
publication logs and the two ScenePerformance run folders above. Final native
SHA-256: `FDB16E1A15674D22A313E2A54A0F8E21E6DBF288E8032E8234A0E895CBAC1485`.
Compute shader SHA-256: `9E971974A117DA7B1B8E6BDAA77000F364B6DD6BB4CA4C4DDCC27D2CB966E997`.
Release net48/net10 and native/shader assets are deployed to Pulsar Legacy and
Interim. The changes affect Vulkan renderer internals; no Anomaly guest API or
new backend-neutral capability is introduced.

**Exclusive-mode limit:** the old harness's `-Fullscreen` switch never enabled
Vulkan's separate exclusive option. The new `-ExclusiveFullscreen` switch
records actual native acquisition and fails a fallback. All three explicit
exclusive attempts recorded zero acquired samples and fell back to ordinary
fullscreen; native exclusive presentation remains unaccepted. The earlier
sustained zero-sample stall was not independently reproduced. The two proven
corruption/frame-loss defects above are fixed without claiming a separate
exclusive-mode recovery defect has been demonstrated or repaired.


## Recording reuse and compute-chain merge, 2026-11-01

Three Vulkan-internal recording cuts preserve the existing GPU selection and draw order:

- Cache conservative actor/view membership from recording-snapshot actor versions
  and the view fields read by recording_member. Recompute changed actor/view bits,
  then reduce the same family masks and ascending batch lists. A cold scene resets
  the cache; Build's live rows are never used by this cache.
- Reuse merged-run plans when ordered stock batch identities and intervening owner
  positions are unchanged. Topology publication, main-view remapping and view-count
  changes invalidate the plan. Each fenced frame slot uploads its table only when
  the plan revision changes. GPU argument compaction still runs every frame.
- Prepare the run table before culling and dispatch stage 10 inside the existing
  compute chain. Stage 3's compute-to-compute dependency remains; one final
  compute-to-graphics dependency publishes all outputs. This removes the separate
  compaction pipeline/set binds and two redundant barriers. The host table flush
  now precedes the existing host-to-compute dependency. See the Khronos
  [synchronization contract](https://docs.vulkan.org/spec/latest/chapters/synchronization.html)
  and [dispatch binding contract](https://docs.vulkan.org/spec/latest/chapters/dispatch.html).

Pertam saved-camera runs use 1920x1080 ordinary fullscreen, the split with
two build stages, the same quality and all resident GPU policy flags, with the
render limiter lifted to 1000 Hz. These are not native-exclusive measurements.

- Recording laps: 5.4546 -> 4.8625 ms (10.9% less). The combined opaque-reference,
  entry-building and run-plan preparation laps fall from 1.2889 to 0.8113 ms.
  Membership/stock preparation falls from 0.8964 to 0.7920 ms. Run plans reuse on
  82% of recorded frames. Whole-frame membership reuse is zero here; the cache
  benefits come from individual actor/view reuse.
- Initial ordinary runs without recording timers (provisional: no authenticated
  full-view lock): cuts disabled, 6.55755 ms / 152.50 fps,
  4,302 accepted samples; final cuts, 5.85300 ms / 170.85 fps, 4,799 accepted samples.
  These initial observations are not the accepted matched comparison. They do
  not establish a 12% matched throughput gain or acceptance of other cameras/hardware. The caches alone were nearly
  flat (154.22 fps); the compute-chain merge supplies the clearer improvement.
- Main recording remains about 1.006 ms and spot recording 0.679 ms. The final
  GPU frame sample is about 3.07 ms. The 240-fps goal and the plan's opaque CPU
  budgets are not met; no GPU-default promotion is made by this checkpoint.

The accepted ordinary pair repeats both lanes with the same authenticated full
camera/projection/environment source (SHA-256
F38C63F2D0AC6B2B380108A7B7E15B64005CE0936FE071607CBB64AB4563FDD6):
original native FDB16E1A, 6.37658 ms / 156.824 fps / 4,423 accepted frames;
final native 5AE59064, 5.82825 ms / 171.578 fps / 4,836 accepted frames.
Both benchmark-frame.json receipts have matching Frames/AcceptedFrames, zero
camera/environment mismatches and SimulationPaused=false. This is about 9.4%
more throughput in one authenticated saved-camera pair, still below 240 fps.
The first locked attempts were rejected and retained with failure.txt: their
inputs matched, but the audit counted telemetry-skipped frames omitted by the
FPS list. The harness now calls ObserveBenchmarkCompletedFrame in the same
accepted-frame branch as Frames.Add and retains the strict equality/mismatch
checks. Their failed runs are not timing evidence.

Evidence runs under TestResults/ScenePerformance:

- baseline recording: Vulkan-1748c6ba146a4018afef98ac603ca69d;
- cache-only recording: Vulkan-9d14b877eda74df69e3fa8cf8115c1b3;
- final recording: Vulkan-474175df56bb49d396b91f344b137a63;
- ordinary cuts disabled: Vulkan-fe55c847932a493ca50068ddc94f2719;
- ordinary caches only: Vulkan-4db3651dd1f64b20b83254e5886d1efc;
- ordinary final: Vulkan-38064a5039f04bbb8cef1bb6ab4e3d79;
- final split frozen/validation: Vulkan-6d0db6aae7aa477e9d7c8e8d79ea1d7b;
- accepted locked before: Vulkan-c408688c8087475c9d4696590d53f9ef;
- accepted locked after: Vulkan-b25dc25a47f446439b0eeb3f50bba153.

The final frozen lane reports validation enabled/available, no validation-error
callbacks and no queued-GPU-frame-loss diagnostics. All three screenshots match
outside the animated welder region (x=872..1090, y=489..548). Control versus return
changes 110 pixels; treatment versus the settled return changes 108; treatment
versus the first control changes 158. All differences occupy that same region.
This is scene-noise-bounded agreement, not byte-identical whole-screen output or
per-frame presentation proof. The treatment image and amplified difference were
visually inspected. Split mode captures no shadow/probe readbacks.

Three opaque CTests pass, including 136,943 reference checks (243 new cache/oracle
mutation checks). Focused retained-spot raster passes 25 checks; native/GPU NEW
ordering passes 66. The live scene suite passes 180 with its original baseline
policy fixture, and 181 with every resident policy after correcting two fixture
assumptions: sparse appearance admits the 32 dummy overrides previously used to
force fallback, and the later sparse OFF/ON/OFF case must establish its starting
state. The original FDB16E1A native binary fails the old all-policy fixture too.
The corrected hybrid test uses highlight identity to force a genuinely managed
caster and explicitly checks both ownership fields. The broader stock raster
OLD-0 failure documented above remains outside this focused raster acceptance.

Raw evidence: recording-*.json, recording-cut-summary.json,
recording-folded-{ctest,spot,group,live-default,live-all-policies}.log,
recording-original-all-policies-live.log and recording-folded-frozen-compare.log
under TestResults. Existing unused fragment-output warnings remain; the checked
GPU suites report zero core/synchronization errors.

Release native and net48/net10 builds succeed and assets are deployed to Legacy
and Interim. Both deployed native hashes match the tested final binary:
5AE590640BBC39618C183D6DFF8D492A6536E7A142B686B3707E858A89BE9382.
The cull shader is unchanged from the flash fix. Diagnostic cache-disable switches
and recording-label interpretation are documented in the harness README.
No new Anomaly contract or DX11 capability is introduced by these Vulkan internals.

Before selecting another optimization, reconstruct the complete frame pipeline,
its repeated work and critical dependencies. The user's direction is to choose the
greatest structural gains from that evidence, not extrapolate a next patch from
one lap's rank alone.

### Structural recording continuation (2026-11-01)

The subsequent combined build is native
`316E5D1003FACBCD87C7B6F46A2D0E35EF64434FD75468CDFC781B441E26729D`,
compute SPIR-V
`7D2F009CD035E4B7E65E9CC073EFAB9E9A9890F5113DADAAEDE331CBBCC42244`,
and net10 plugin
`C1FCF20743BBC1ACE6FCE080DB68A661EDAB12B372307E83C56F17A1A37FF7D1`.
It includes dense Build-owned visibility, compact native predicate reads, exact
membership/list/main-order reuse, parallel NEW/conditional-spot recording,
geometry proof reuse, and fused retained-group preparation. CPU/GPU quality and
the retained-scatter guard are preserved. Vulkan-only command recording leaves
the Anomaly host contracts and feasible DX11 behavior unchanged.

With core/synchronization validation enabled, legacy and fused native reference
tests pass 137,188/137,189 checks. The 64-view four-light fixture compares 234
HDR/G-buffer/depth products across both frame slots, with exact predicates at
combined static/dynamic views and view 63. Legacy serial passes 471 checks;
fused parallel passes 705. Actual spot workers are 0/4 and compute dispatches
are 10/8, respectively. All compared products match exactly. The legal API rejects
an insufficient reference capacity before dispatch; rejection/recovery is tested
without bypassing that guard. Three CPU admission/registry/ownership CTests,
32 staged-publication checks and 181 all-policy live checks pass.
The retained-spot span canary passes 25 checks. Tracked extended-geometry
production passes 92 checks using a fresh process-private TEMP/TMP source cache:
false predicates receive no invented production credit and owner bundles retire
after completion. The first tracked attempt failed before registration because
an existing shared temporary source-cache entry lacked PixelStage.hlsli; its log
is preserved and that shared cache was left untouched.

The healthy real-HWND FIFO test records 35 FIFO frames out of 48. Two loader-level
fault tests reject a real FIFO frame or upload with
`VK_ERROR_OUT_OF_HOST_MEMORY`, after a caller enters its timeline wait. Both
interrupt readback, preserve the first error through later API calls, cancel
later dependent submits and retain the successful submitted/presented totals
(2/2 before and after). Whole-process times including destruction are 0.71/0.68 s;
validation remains enabled with zero errors through teardown. Copy-queue failure
and actual device-loss injection are outside these tests. Async submission
remains opt-in. See `TestResults/fifo-terminal-hwnd-final.log`.

Paused same-process full-scene run
`Vulkan-7fcd3a8381ea4815889a64ce698608e4` completes all three 1920x1080 ownership
captures with validation enabled. Treatment differs by 210/6,220,800 RGB channel
values (maximum 21); the return control differs by 335 (maximum 18). Differences
are localized to the welder effects (treatment bounds x862..1090, y471..658),
and the scene/difference images were inspected. This is a screenshot diagnostic,
not exact pixel parity or shadow/probe readback coverage. The focused depth
fixture above supplies the latter shadow comparisons. The initially attempted
combination of BenchmarkFrame and paused SelectionAudit was rejected by the
harness before game launch and is not an accepted run.

Ordinary locked-scene throughput is measured separately with diagnostic timers
and visibility verification disabled; see the GPU-driven opaque plan for receipts.

### Advanced startup settings and UI (2026-11-02)

The Vulkan config now has an Advanced button and Anomaly exposes a matching
Vulkan/Advanced RHUD page. Both edit the same 44 rendering/scheduling preferences.
Optimized preferences default on for new and old configs. BackendFactory applies
them before the renderer's explicit type initializer, publishing values to the
managed process environment and native CRT. Explicit nonempty environment
overrides remain authoritative/read-only in the UI. Empty shell entries are
treated as unset; the first two UI audits exposed that distinction before it was
corrected. Native pass preparation safely falls back when a prerequisite is off.

AdvancedRenderingTests passes 184 checks in optimized and disabled-prerequisite
cases on each of net48 and net10. These cover migration, XML persistence,
independent snapshots, explicit overrides, empty entries, every setting's
restart/revert state and matching managed/native getenv values. BootstrapTests
passes 59 checks. Anomaly's TerminalStatus tests preserve server glyph font/size
while changing color, and reject an unsupported public formatting contract on
both runtimes. Release builds pass for Vulkan and shared/DX11 Anomaly. The wiki
canvas TypeScript check passes.

Private validation run `Vulkan-f7400372ffe343cdaf89ce01010bdf52` verifies normal
startup defaults with harness product overrides cleared: FrameSplit and both
build stages are active, the cache control is editable, and an actual MyGui
checkbox changes the pending restart state. Reverting clears it. The mounted
Master terminal label is checked for Color.Yellow and Enabled=true after a change,
and Enabled=false after revert. The 1920x1080 vanilla screenshots were reviewed:
the exact requested warning and yellow restart text are visible and fit.

RHUD visual acceptance was completed in fresh private run
`Vulkan-498889e50c5b48c698b89bc2c07beedb`. The earlier captures were obscured by
an orphan `MyGuiScreenIntroVideo` drawing `Textures/GUI/Screens/main_menu_overlay.dds`
over the loaded world. The harness started world loading on a timer before startup
finished; it now waits for the main menu and rejects a surviving intro screen.
The passing run has only gameplay/HUD screens and no full-screen sprite overlay.
The reviewed clean/restart captures show the actual Advanced page, exact warning
and yellow restart notice. The mounted notice also clears on revert. FrameSplit=1
and BuildStages=2 remain active. Cumulative counters report 6540 HUD billboards
collected, 6541 emitted and zero disabled; emission can include verification/retry.
No Anomaly host workaround or renderer feature downgrade was needed.

Late packet-list samples and producer hooks added after JIT compilation were
misleading during diagnosis: the former saw already-consumed queues and the latter
could miss inlined calls. Temporary Master producer hooks were removed. Audit-only
ownership counters and full-screen sprite snapshots retain the deciding evidence.

## Render-thread regression on Pertam, 2026-12-09

All lanes: hidden window, fullscreen, uncapped, Pertam-Orbit, product defaults, async submit, matched frame F38C63F2.

| Lane | Interval ms | CpuMean ms | Present call ms | GPU ms |
|---|---|---|---|---|
| HEAD 1.8.0 (decoupled present on) | 15.82 | 13.74 | 15.07 | 5.60 |
| Decoupled present off, no Anomaly (2 runs) | 6.30 / 6.40 | 4.55 / 4.54 | 0.36 | 5.48 / 5.50 |
| Decoupled present off, Anomaly idle (2 runs) | 5.01 / 6.42 | 2.95 / 4.69 | 0.38 / 0.36 | 3.44 / 5.61 |
| Decoupled off, CPU opaque path (no GPU opaque) | 4.69 | 1.54 | 0.38 | 2.65 |
| Both fixes, no Anomaly (2 runs) | 4.61 / 4.61 | 2.63 / 2.58 | 0.35 | 3.19 / 3.20 |
| Both fixes, Anomaly idle (2 runs) | 4.59 / 4.71 | 2.60 / 2.55 | 0.36 | 3.21 / 3.20 |

Findings:

1. **The decoupled present worker caused the jump to about 15 ms.** Its `vkQueuePresentKHR` now blocks for about 15 ms. The fault follows the decoupled worker, not the queue family: `SE_VULKAN_PRESENT_FAMILY=0` did not help. The render thread waits on it through the worker's two-task queue. Vulkan 1.4.357 (driver 621.01) since November 5. The default is now off.
2. **The GPU-driven opaque compute cull is 14 times slower than in November.** It now takes 2.54 ms against 0.34 ms. Stage 9 (MembershipCounts) alone went from 64 µs to 2,285 µs, with the same SPIR-V. Its buffers use `GpuOpaqueDeviceLocal`, which places them in the DEVICE_LOCAL|HOST_VISIBLE BAR heap. On this box Resizable BAR is now off: BAR1 is 256 MiB, with 227 MiB already used at idle. Dropping the policy, so the buffers go to plain host memory, makes the cull worse (5.8 ms; 81.7 ms cadence). The remaining over-4.17 ms CpuMean is GPU back-pressure from this 5.5 ms GPU frame; the variance between runs follows the GPU time.
3. **Fix: `spot_signatures` lives in VRAM.** It is about 3 KB per actor and only the GPU uses it, yet it sat in the BAR heap. Allocating it as a GPU working buffer, zero-filled on the GPU, brings MembershipCounts back to 116 µs and the whole cull to about 0.37 ms. The GPU frame drops to 3.2 ms and the render thread to about 2.6 ms, with or without Anomaly idle. Two earlier attempts crashed with an access violation in `NativeBackend.PublishGpuScene`. The same one-line change ran cleanly three times on 2026-12-10, once with a native crash tracer armed. The earlier crashes were not reproduced, and their cause is not known.
4. The other opaque inputs (families, parts, selectors, per-slot actors and views) still use the BAR heap, because the CPU writes them in place. They are small, and the cull is back at its November cost, so they are left as they are.

### What sets the 4.6 ms interval after 1.8.1 (2026-12-10)

Pertam orbit, hidden window, same lane settings. Measured with CpuDetail + NativeCritical (Vulkan-d79fc9bf…) and the pipeline census + record laps (Vulkan-ec782593…).

- **Critical path: the native recording thread, plus the hand-off into it.** Recording takes about 3.6–4.0 ms per frame (record laps total 3.58 ms; RecordOwner reads 4.74 ms with the per-API timers on). After each recording ends, the recorder sits idle about 0.66 ms ("launch gap") until the launch thread starts the next one. 4.0 + 0.66 ≈ the 4.6 ms interval.
- **The launch thread waits on the recorder at `EndUploads`.** `sevk_end_uploads` is not deferrable, so frame N+1's launch blocks until frame N's recording ends: 11,259 waits, about 2.2 ms per frame. After waking, it runs the rest of the launch in order before the recorder can start again: upload flush, quality setters, guest frame inputs, `BeginFrame`, sprites, `SubmitFrame`. Measured from record end: the launch thread is awake at 95 µs, has replayed at 142 µs, starts `BeginFrame` at 471 µs and launches at 656 µs.
- **Not the limiter:**
  - The render thread: about 3.2 ms with present and the game loop.
  - The GPU: about 3.2–3.4 ms.
  - The present call: 0.35 ms.
  - The upload batch's present join: 1.2 ms total across 1,049 flushes.
- **Biggest recording laps:**

  | Lap | ms |
  |---|---|
  | Prepare opaque reference | 0.405 |
  | New main record | 0.342 |
  | Spot shadows | 0.322 |
  | Prepare pass GPU | 0.295 |
  | G-buffer voxels | 0.190 |
  | New main wait (on parallel main workers) | 0.188 |
  | Particles | 0.137 |
  | Transparency | 0.121 |
  | GPU spot wait | 0.111 |

To get under 4.17 ms, remove about 0.45 ms from the recorder's cycle:

1. **Overlap the hand-off.** Make end-of-uploads and the launch-tail setters deferrable, as `QueueWorld` already is. Then frame N+1's launch is fully queued while frame N records, and the recorder starts again at once. This targets most of the 0.66 ms gap.
2. **Trim recording.** Targets: the opaque cull's CPU-side preparation, the main-record and spot-shadow waits, and the probe and voxel laps.

#### The hand-off gap in detail (2026-12-10)

The pipeline census now lists every native call made between a recording's end and the next launch (`GapSites`: entry offset, start offset, duration). With the record laps on, it also adds the waiting call's wake and replay times. Steady-state timeline, in µs after the recording ends (Vulkan-8c97e7e1…, Vulkan-8697950e…):

| µs | Step |
|---|---|
| 101 | Launch thread wakes from its wait in `sevk_end_uploads` |
| 103–158 | Deferred native calls replay |
| ~160–245 | Upload batch flush |
| 458 | `sevk_set_hdr_quality` |
| 471–588 | `sevk_begin_frame` (105 µs; about 43 µs of it waits on the GPU for the frame slot) |
| ~577 | Sprites |
| ~650–710 | Guest frame callback and the launch |

**A record-end spin made no difference.** I tried sleeping until about 250 µs before the recording's expected end and spinning for the rest, to cut the 100 µs wake. Paired lanes measured 4.66 / 4.62 ms with the spin and 4.55 / 4.63 ms without, so it was reverted.

Most of the gap is serial by design. `BeginFrame`, the deferred-call replay and the upload flush all need the renderer's single frame state, which the recorder holds until it finishes. `BeginFrame`'s result also steers the managed launch, and the guest frame callback runs inside the open frame. Overlapping them with the recording needs two independent sets of frame-opening state, with `BeginFrame` for frame N+1 running while frame N records. That is a re-architecture, not a toggle.

#### Trimming recording time (2026-12-10)

Record laps and the GPU-scene CPU cost buckets on Pertam:

- **Kept: cached distance-fade flag.** `opaque_reference_control()` scanned every GPU-opaque part (`std::any_of`) once per frame on the recording thread, about 0.37 ms. The flag is now derived whenever `gpu_part_inputs` is replaced. Paired against the 1.8.1 DLL:
  - Frame interval: 4.41 / 4.45 ms against 4.62 / 4.69 ms without Anomaly, and 4.48 / 4.57 ms against 4.58 / 4.77 ms with Anomaly idle.
  - Render thread: about 1.8 ms instead of about 2.6 ms.
- **Not kept: worker caps.** Raising the main-pass secondary cap to 6 and the spot-map recording cap to 8 moved about 0.08 ms of laps and did not change the interval.
- **Not kept: latched recording membership.** Membership (`prepare_opaque_stock`) costs about 0.30 ms per frame; on the orbiting camera its cache never reuses. Built at the world-queue latch, it cut recording from 4.14 to 3.56 ms (launch to record end), but the interval did not follow:
  - Built inline at the latch, it lengthened the world queue that stage A's gate waits on (`StageGate` 0.52 to 0.75 ms).
  - Built as a pool job, it competed with stage A for workers: the interval was 4.55 ms with it and 4.45 ms without, across three pairs.
- **Where the limit is now:** the recorder spends about 3.6–3.9 ms per frame. The limit is now stage A, the frame-build thread: `BuildThread` about 4.4 ms wall per frame, including about 0.5–0.75 ms waiting at the stage gate for stage B's world queue. The render thread waits for it (`BuildJoin` about 2.8 ms). The next trims belong in stage A: native pass commits and publication (about 1.1–1.3 ms), the GPU-resident queue (0.41 ms), actor traversal (0.32 ms), and the gate wait.

#### Trimming the frame-build stage (2026-12-10)

**Correction to the section above.** From 12:50 to 16:21 the native deploy did not reach `Assets/Native/win-x64`, so the harness ran one 12:50 DLL in every lane. The latched-membership comparisons and the paired numbers above measured that DLL, not the code described, so treat them as unverified. The batch below checks that the deployed DLL hash matches the build. Its baseline is 1.8.1 built from `dbdc455`, plugin and native.

**Where stage A's time went.** Stage A is the frame-build thread, at about 4.25 ms per frame:
- **`NativePassCommits`, 1.0–1.1 ms.** About 370 GPU-owned actors are re-committed every frame because moving grids dirty every child actor. Measured with timestamp accumulators at steady state, per frame:
  - Native update call: 0.49 ms. Of that, `registry.update` is 0.40 ms.
  - Support check: 0.20 ms.
  - Building inputs: 0.17 ms.
  - Main-owner update: 0.08 ms.
- **`GpuResidentQueue`, 0.43 ms.** This is native CPU work, not a wait: the census counted no latch waits. Per frame:
  - `changed()` copies: 0.12 ms.
  - Delta build: 0.13 ms.
  - Rebind and upload-mirror copies: 0.06 ms.
  - Frame validation: 0.06 ms.

**Changes:**
- **Managed:**
  - The update and appearance lists and their arrays are reused, and prefix counts go over the interop. This removes about 0.7 MB a frame of allocation.
  - `GpuModelSupported` is cached per model.
  - `PublishGpuScene` checks `gpuOwnedActors` instead of running a LINQ count over all 6,338 actors.
- **Native:**
  - `Registry::update` moves a pose-only actor's previous appearance table across instead of copying it and re-validating it through a `std::set`. Duplicate checks use sorted vectors.
  - The queue reserves its vectors and moves changed actors into the upload mirror.
  - `sevk_gpu_opaque_registry` passes all 48 checks.
- **Results (CpuDetail):**
  - `NativePassCommits`: 1.0 to 0.80 ms.
  - `GpuResidentQueue`: 0.43 to 0.33 ms.
  - `BuildThread`: 4.25 to 4.03 ms.
  - No "GPU-scene frame missed" messages.

**Paired batch.** Interleaved, hidden window, two rounds, interval in ms:

| Lane | New | 1.8.1 | New + `SE_VULKAN_STAGE_GATE=1` |
|---|---|---|---|
| No Anomaly | 4.277 / 4.229 | 4.638 / 4.688 | 4.255 / 4.160 |
| Anomaly idle | 4.314 / 4.216 | 4.769 / 4.734 | 4.325 / 4.186 |

- Present calls are about 0.33 ms (1.8.1: about 0.36 ms).
- GPU time is 3.1–3.4 ms in every lane.
- `CpuMean` rose from about 2.7 to about 3.5 ms. The render thread's own work did not grow; with stage A shorter, it spends more of each frame waiting in `BuildJoin` (2.39 ms of a 4.0 ms frame in CpuDetail).
- The native stage gate is within noise of the default (−0.05 / −0.07 ms without Anomaly, +0.01 / −0.03 ms with), so it stays opt-in.

**What still sets the interval.** The interval is about 4.2–4.3 ms, so 4.17 ms is not yet met.
- **Stage A, about 4.0 ms in CpuDetail.** The remaining costs are about 370 per-frame pose commits (managed about 0.5 ms, native about 0.55 ms) and the 0.5 ms gate wait.
- **The recorder, about 3.6 ms from launch to record end,** plus the hand-off gap.
- **The structural fix** is to send moving grids as one root pose plus parent-relative children, so a grid move costs one update instead of one per block. That is a GPU-scene contract change; DX11 needs no counterpart.

#### Root-relative GPU poses (2026-12-10)

**Why.** On Pertam about 370 GPU actors are re-committed every frame. The census showed that about 345 of them are children whose pose relative to their root is unchanged, hanging off about 11 roots. A grid move dirties every block actor under it (`AcceptTransformNotification` recurses into the children).

**Contract.**
- `SevkGpuSceneActor` gains a root binding: root owner, a 4×3 root-relative matrix, a relative scale and the local box.
- `sevk_gpu_scene_root_poses` sends root world matrices.
- The registry keeps the bindings per root. For each moved root, it recomposes every bound child the way the game does:
  - World is the relative matrix times the root world.
  - Bounds follow VRageMath's `BoundingBox.Transform(MatrixD)`.
  - Scale is the root scale times the relative scale.
  - The parent inverse is recomputed for parented OLD actors.
- A root re-sent without moving, or a child whose composed pose is unchanged, keeps its revision. An earlier build re-revisioned them and raised GPU time from 3.2 to 3.6 ms through cached-depth invalidation.
- The registry test passes 53 checks, including composition, bounds and unbinding.

**Managed.**
- The actor frame records the chain of the game's relative transforms up to the group root (`RootRelativeOf`). It is valid only when every link is valid; the game composes child worlds from the same values.
- A pose-only commit whose root, relative chain, local box, scale, flags, group, family and source are all unchanged is skipped.
- Each moved root (by world index) sends one pose.
- This runs only with GPU-owned inputs.

**Correctness.** Over 2.7 million skipped commits, `SE_VULKAN_GPU_ROOT_POSES_VERIFY=1` found a maximum difference of 0 between the composed pose and the game's world matrix. No GPU-scene frames were missed.

**Cost (CpuDetail).**
- `NativePassCommits`: 0.80 to about 0.5 ms.
- `NativePassPublication`: about 1.30 to about 0.9 ms.
- About 3 root poses a frame.

**Paired, no Anomaly, three pairs.** The box was noisier than in the batch above.
- Root poses on: 4.372 / 4.413 / 4.234 ms, mean 4.34 ms.
- Root poses off: 4.549 / 4.379 / 4.472 ms, mean 4.47 ms.

**Where the limit is now.** The recorder, at about 3.7 ms from launch to record end, plus the hand-off gap. The next candidate is moving recording membership (about 0.31 ms a frame, `RecordingMembership`) off the recorder. Its earlier test ran the stale DLL and needs repeating.

**Scope.** This contract is internal to the Vulkan GPU scene. DX11 has no counterpart to change, and it is not an Anomaly framework gap.

#### Recording membership at the latch, retested (2026-12-10)

**What moved.** Recording membership (`RecordingMembership`, about 0.31 ms a frame) now runs in a pool job:
- `latch_opaque_reference_queued` starts it on stage B, so it neither lengthens the world queue nor waits on the recorder.
- `apply_opaque_reference_queued` joins it at record start and swaps the queued lists in.

**Safety.**
- The membership caches update incrementally, so the job writes a persistent `latch_batches` and copies it into the queued frame.
- A new latch joins the previous job before touching the caches.
- Publication already waits until no latched frame is unapplied.
- A frame applied without lists falls back to the uncached build on the recorder, which leaves the caches alone.

**Correctness.** `SE_VULKAN_GPU_OPAQUE_LATCH_VERIFY=1` rebuilt the lists uncached on the recorder: 6,029 of 6,029 frames latched, 0 mismatches, no missed frames.

**Paired, hidden window, two rounds.** The deployed DLL hash was checked.

| Lane | Latched | On the recorder (`=0`) |
|---|---|---|
| No Anomaly | 4.131 / 4.006 | 4.178 / 4.416 |
| Anomaly idle | 4.131 / 4.059 | 4.268 / 4.257 |

- GPU time is 3.1–3.5 ms in every lane.
- Present calls are 0.32–0.37 ms.
- `CpuMean` is 3.3–3.5 ms latched and 3.5–3.8 ms on the recorder. Most of that is the render thread waiting in `BuildJoin`.

**Result.** With the frame-build trims, root-relative poses and this change, every latched lane is under the 4.17 ms target. The earlier "not kept" result for this change ran the stale 12:50 DLL and is superseded.

## In-place GPU-scene membership, 2026-12-13

**Problem.** In the spectator flight's 1500 m/s planet leg, the GPU-resident scene republished its whole topology 71 times in 20 s: snapshot 2.8 s, initialize 1.9 s, buffer init 1.3 s. Environment items streaming in and out (dead/desert trees and bushes, several hundred adds and removes each) caused it. Every registration or removal changed the actor count, and that forced `publish_gpu_scene`.

**Change** (`SE_VULKAN_GPU_OPAQUE_IN_PLACE`, default on; Vulkan-only, because DX11 has no GPU-resident scene):
- **Spare slots.** A derived-capacity publication appends spare actor slots (`_SPARE_SLOTS`, default max(64, live/4), capped at 8,192 actors) and spare source rows. Each spare copies a live actor's family, so batch ranges follow the population. Spares are invisible and owned by no registered actor.
- **Headroom.** Reference/draw capacity gets 25% headroom, and OLD families' batch ranges get n/4+1 extra instances. Spares and headroom are dropped if they would exceed the storage limits.
- **Placement.** `gpu_scene_place_members` tombstones removed actors, puts added actors of published families into free slots (same family first), and appends new instance sources to the mapped source buffer. It validates the prospective table first, and on any failure (slots, family, source rows, capacity) falls back to one full publication.
- **Registration window.** On the managed side, actors of a model not yet published register every `_REGISTER_FRAMES` (default 8) frames, drawn by the CPU path meanwhile. The first publication is never deferred.

**Defects found on the way.**
- Spares raised a real scene past the 8,192-actor admission limit at the first publication. The fix caps the spare count.
- Spare slots (handle 0) entered `actor_indices`, so placement treated a spare as a removed actor. That put one slot in the pool twice, and the game failed with "invalid appearance update range". `GpuOpaqueStockRaster --resident-delta-only` with `SE_VULKAN_GPU_OPAQUE_SPARE_SLOTS=1` reproduces that failure on the unfixed DLL.
- Test projects copy `Assets/Native/win-x64/se_vulkan_native.dll` into their own bin at build time. After `build-native.ps1 -Deploy`, rebuild the test project, or it runs the previous DLL.

**Tests.**
- `GpuOpaqueStockRaster --resident-delta-only` (new lane; needs `SE_VULKAN_GPU_OPAQUE=1`, `_DEVICE_LOCAL=1`, `_RESIDENT_DELTAS=1`, `_OWNED_INPUTS=1` in the parent shell) covers in-place removal, addition with an appended source (colour and depth), remove/add churn, three additions in one frame, retained publication count, and exactly one publication for an unpublished family. Results: 158 checks in place (also with one spare), 120 with `_IN_PLACE=0`, zero core/synchronization errors.
- `GpuSceneLiveTests`: 183 checks in place, including the registration-window check; 181 with it off.
- `WorldPassGpuTests` (551) and `VoxelGpuTests` pass.
- The full stock raster lane still stops at the older OLD-0 pixel mismatch noted above.

**Paired flight** (Pertam, product defaults, CPU detail; `_IN_PLACE=0` run `Vulkan-fb60e058…`, then on `Vulkan-5c3a7dc8…`):

| Leg | Frames off / on | Median ms | p99 ms | >50 ms frames | Republishes |
|---|---|---|---|---|---|
| rock-150 | 5,964 / 6,160 | 3.11 / 3.00 | 7.1 / 7.3 | 4 / 1 | 3 / 0 |
| planet-500 | 1,608 / 1,786 | 8.72 / 8.59 | 115 / 48 | 35 / 18 | 27 / 6 |
| planet-1500 | 98 / 407 | 148 / 14.3 | 670 / 466 | 87 / 51 | 74 / 15 |

The remaining planet-1500 republishes are new models and capacity fallbacks. Clipmap and voxel work dominate that leg's tail now.

## Voxel clipmap stall at 1500 m/s, 2026-12-14

**Measured.** In the 1500 m/s planet leg, `Clipmaps` (voxel message flush plus clipmap update) averaged 6.9 ms per frame, with single frames up to about 470 ms. Each batched native call carried 1,000–2,000 cells. Temporary timers in `apply_voxel_meshes` (run `Vulkan-3f822c52…`) split its 2.9 s:
- removals 1.1 s;
- post-upload bookkeeping 0.7 s;
- `collect()` 0.5 s, almost all in one 485 ms call;
- staging copies, arena allocation and command recording about 0.55 s combined.

The GPU copies were never the problem.

**Causes and fixes.**
- **Model scan.** `NativePassScene::invalidate_dependency(3, mesh)` walked every pass model and part for each voxel mesh removed or uploaded, and bumped `structure_serial` even when nothing matched. Models now keep a per-mesh reference count, so a mesh no model uses returns at once.
- **Retired list.** `collect()` erased completed entries from the `retired` vector one at a time, which is quadratic for tens of thousands of retired voxel meshes. It now compacts in one pass.
- **Part repack.** Cell Apply split each multi-material cell into per-part geometry through a `Dictionary` remap on the build thread. `Batch.Commit` now prepares all the batch's cells in parallel with per-thread array remaps, keeping first-use vertex order. Uploads stay serial and in order (`SE_VULKAN_VOXEL_PARALLEL_REPACK=0` restores the owner-thread path). Apply time per leg fell from 759 to 60 ms. The total gain is small because the native side dominated.

**Result** (timer runs, before `Vulkan-3f822c52…` and after `Vulkan-e6a85e89…`, both with the parallel repack):

| 1500 m/s planet leg | Before | After |
|---|---|---|
| Native voxel time | 2,886 ms, 222,543 cells | 1,252 ms, 279,362 cells |
| Removals / post / collect | 1,113 / 715 / 496 ms | 465 / 67 / 13 ms |
| `Clipmaps` per frame | 6.94 ms | 3.02 ms |
| Frames in 20 s | 549 | 1,108 |
| p99 / max frame | 403 / 961 ms | 153 / 277 ms |

The asteroid and hold legs are unchanged. The slow frames left in this leg are mostly the render thread waiting on a build thread that did little work, with gen-1 collections in the same frames: allocation churn from per-cell vertex and index arrays.

**Tests.**
- `VoxelGpuTests` adds a multi-material check: four two-material cells in one batch, compared with a dictionary-repack reference. It passes with the parallel repack on and off.
- `WorldPassGpuTests` (551), `GpuSceneLiveTests` (183), `GpuOpaqueStockRaster --resident-delta-only` (158) and the stock geometry replace/remove lanes pass.

## Voxel part geometry off the GC heap, 2026-12-14

**Problem.** After the clipmap fixes, the slow 1500 m/s frames ran several gen-1 collections each. Every voxel part kept its vertex and index arrays for the cell's lifetime, because foliage generation reads them later. Streaming thousands of cells a second therefore promoted that geometry out of gen 0. Multi-material cells also allocated a full-cell copy first.

**Change.** `VoxelGeometry` holds a part's geometry in `Marshal.AllocHGlobal` memory:
- `UpdateMesh` copies the cell straight into it.
- `CellMesh.Prepare` packs each material part into its own geometry, or hands the cell's geometry to a single full-range part, whose indices it now validates.
- Retirement, cell disposal and failed or skipped applies free it. A finalizer covers anything missed.
- The batched upload passes its pointers without pinning and reuses its packing arrays.
- `VulkanFoliage.GeneratePoints` gains a pointer overload; the array overload validates indices and forwards.
- Native memory has no GC safety net, so `FlushMessages` and `Update` wait for a running plan-ahead worker (which can read part geometry for foliage) before any cell can be freed.

**Tests.**
- `VoxelGpuTests` reads the multi-material result through `VoxelGeometry`, and adds "every cell's native geometry is freed when its part retires or its actor unloads". It passes with the batch and parallel repack on, with the parallel repack off, and with the batch off.
- `WorldPassGpuTests` (551), `EnvironmentGpuTests`, `GpuSceneLiveTests` (183) and `GpuOpaqueStockRaster --resident-delta-only` (158) pass.
- `GuestDepthGpuTests` fails "accepted froxel history reduces current center-pixel rejection" with and without this change.

**Build pitfall found on the way.** Restoring a source file with `Copy-Item` keeps its old timestamp, so MSBuild skips recompiling it. The deployed native DLL kept temporary diagnostics until the file was touched and rebuilt. Check a deployed DLL for leftover diagnostic strings after such a restore.

**Paired flight** (this change `Vulkan-8871adac…`, then HEAD `Vulkan-ac8200b1…`, same native DLL):

| Leg | gen0 / gen1 / gen2 | GC pause | p99 / max frame |
|---|---|---|---|
| planet-500, HEAD | 465 / 212 / 2 | 1,621 ms | 21.4 / 145 ms |
| planet-500, native geometry | 288 / 62 / 1 | 960 ms | 17.9 / 168 ms |
| planet-1500, HEAD | 441 / 250 / 3 | 1,895 ms | 159 / 302 ms |
| planet-1500, native geometry | 284 / 84 / 0 | 1,175 ms | 150 / 250 ms |

Rock legs, with no planet streaming, run about 200 gen-0 collections and 450 ms of pause per 20 s leg in both runs, so the voxel share of the planet-1500 pause fell from about 1.45 s to about 0.7 s. Frame-time tails moved little: the planet-1500 leg's 99th percentile and its count of frames over 50 ms (53 vs 60) stayed within noise. Its remaining slow frames are not mainly GC.

## Remaining 1500 m/s stalls compared with DX11, 2026-12-14

**DX11 baseline.** The same spectator flight on DX11 (`Dx11-346f27b1…` and `Dx11-e6ff2d97…`) also stutters at 1500 m/s: about 70 frames over 50 ms, 13–19 over 100 ms, and a worst frame of 157–180 ms in the planet leg. Its median frame there is 2.8 ms (about 190 fps). The harness backend name is `Dx11`; `DX11` passes PowerShell's case-insensitive check, but the plugin then refuses it with "Explicit backend required" and the game idles at the menu.

**Vulkan slow frames before this work** (`Vulkan-8871adac…`, planet-1500): 60 frames over 50 ms, 47 over 100 ms. GC pause explained under 300 ms of their 7.5 s. Three causes:
- **Foliage bursts.** 500–740 parts entered foliage range in one frame, at about 0.13 ms each for generation and upload, 60–90 ms in total.
- **GPU-scene publications.** 18–20 per leg, about 135 ms each: Snapshot 41 ms, Initialize 55 ms (InitBuffers 37), stock publication 6 ms, plus the idle wait. The new fallback counters attribute them to range overflow (`PlaceRanges`, 8–13) and new families (`PlaceNewFamily`, 5–7). Environment families (trees, bushes) gain hundreds of actors between publications, beyond the `n/4+1` per-family range reserve.
- **Clipmap update with mesh upload.** 30–60 ms of `VulkanVoxels.Update`, including 15–33 ms of native upload. DX11 runs the same clipmap update.

**Change.** Foliage generation is budgeted per frame (2 ms, nearest first, points in parallel).

**Tried and reverted.** Two larger range reserves left the publication count unchanged within noise (13 → 8 → 11 range fallbacks): a growth-sized one (`n+max(n/2,32,2×peak growth)`) and a 64-actor floor for families published after load. The likely cause is that the larger derived argument arena exceeds the storage limit, so publication falls back to the modest reserve. This is unconfirmed.

**Paired result** (`Vulkan-3295cadc…`, then `Dx11-e6ff2d97…`), planet-1500:

| | Vulkan before | Vulkan now | DX11 |
|---|---|---|---|
| frames >50 ms | 60 | 54 | 68 |
| frames >100 ms | 47 | 19 | 13 |
| time in frames >50 ms | 7.5 s | 5.3 s | 5.7 s |
| worst frame | 250 ms | 190 ms | 180 ms |
| median frame | 10.5 ms | 12.1 ms | 2.8 ms |
| GPU-scene publications | 20 | 16 | n/a |

Stall time now matches DX11. About 2 s of it is still publications, which DX11 has no counterpart for. Throughput does not match: the median frame is about four times DX11's, and planet-hold is 5.7 ms against 1.1 ms with no streaming at all. Open work:
- Repartition batch ranges inside the existing argument arena instead of republishing (InitRanges costs 0.7 ms).
- Publish off the frame path, keeping the old topology until the new one is ready.
- Profile the steady near-planet frame cost.

## GPU-scene republish stalls at 1500 m/s, 2026-12-14

**Cause.** The fallback counters attributed the remaining planet-1500 publications to range overflow (`PlaceRanges`, 8–13) and new families (`PlaceNewFamily`, 5–7). Each publication costs about 135 ms: Snapshot 41 ms, Initialize 55 ms, stock publication 6 ms, plus the idle wait.
- **Range overflow.** Every part of a pipeline/page batch shares one batch range, sized at publication from the batch's OLD actor count plus `n/4+1`. Spare slots copy live actors round-robin, so they count toward their copied families' batches. An environment family that takes spares copied from grid families grows its own batch past its reserve.
- **New families.** The registry snapshot published only families that had actors at that moment. Managed code keeps family handles for the session, so a streamed model whose actors had all left before a publication was dropped, and counted as new again when its actors returned.

**Changes.**
- `gpu_scene_repartition_ranges`: on a batch-capacity failure in `gpu_scene_place_members`, the existing per-view argument arena is re-cut from the prospective counts. It tries `n+max(n/2,32)`, then `n+n/4+1`, then the exact count, and gives up (full publication) only if even the exact cut exceeds the arena or the device's indirect-count limit. It waits for the scene to go idle, rewrites `ranges` and each part's `draw_first`/`draw_capacity`, and queues the whole parts table to every slot (`pending_parts`). Frames in flight keep the old cut with their own slot's table. It requires owned inputs (per-slot parts tables). Timed as `RangeRepartition`.
- `Registry::retain`: families of every publication stay in later snapshots while registered. They are pruned when their meshes no longer pass the publication preflight, when a binding patch supersedes them, or when a publication would exceed the texture capacity with them.

**Tests.** `GpuOpaqueStockRaster --resident-delta-only` gains:
- A crowd of 50 actors in its own pipeline batch, with 200 old-family ballast actors at publication so the spares copy another batch. The crowd re-cuts the arena with no publication, keeps the OLD image, and under `SE_VULKAN_CPU_DETAIL=1` the `RangeRepartition` count rises.
- A retained family whose actors all left before another family's publication. Its returning actor places with no publication.

The lane passes with 173 checks (165 with retention off, 158 with repartition off). VoxelGpuTests, WorldPassGpuTests, EnvironmentGpuTests and GpuSceneLiveTests (183) pass.

**Paired flight** (`Vulkan-9440048a…`, then `Dx11-e2c68750…`), planet-1500:

| | Vulkan, foliage budget only | Vulkan now | DX11 |
|---|---|---|---|
| publications | 16 | 3 (2 new family, 1 source rows) | n/a |
| range re-cuts | – | 8 (about 1 ms each) | n/a |
| frames >50 ms | 54 | 37 | 77 |
| frames >100 ms | 19 | 4 | 16 |
| time in frames >50 ms | 5.3 s | 2.9 s | 6.5 s |
| p99 / worst frame | 142 / 190 ms | 75 / 233 ms | 81 / 214 ms |
| median frame | 12.1 ms | 11.7 ms | 2.8 ms |

Stalls at 1500 m/s are now below DX11's. The steady frame cost near a planet is still about four times DX11's (planet-hold 5.5 ms against 1.1 ms).

## Near-planet frame cost, 2026-12-14

**Measurement.** New timers: `VoxelCull` and `VoxelEmit` charge the plan-ahead job's time to the frame that joins it. `VoxelPlanWait` times the wait in `FlushMessages`, which is where `Draw` actually waits for that job. `VoxelSplice` is also timed. The flight's `VoxelCalls` gives per-frame counts (VoxelEmit calls = voxel packets). Run `Vulkan-71b0652f…` and later ones:

| per frame | rock-hold | planet-hold |
|---|---|---|
| frame | 3.2 ms | 5.5 ms |
| voxel cells planned | 143 | 756 |
| voxel packets | 1,875 | 8,779 |
| plan (cull and object constants, job) | 0.27 ms | 1.26 ms |
| emission (job) | 0.29 ms | 1.06 ms |
| `VoxelsAndBillboards` (build thread; mostly the wait for the job) | 0.14 ms | 1.87 ms |
| splice | 0.10 ms | 0.39 ms |
| `QueueWorld` (launch thread) | 0.76 ms | 1.76 ms |
| `StageGate` (build waits for the launch thread) | 0.54 ms | 1.63 ms |

The planet costs about 6,900 extra packets a frame, at roughly 350 ns each across the voxel job, the build thread and the launch thread. A planet cell has about 12 material parts. Each part gets its own packet and its own object-constants block, although the blocks differ only by layout (single or triple material).

**Tried and reverted: parallel plan.** The plan ran in contiguous cell ranges on up to 8 workers, merged in order. The voxel lane passed with it forced on for every frame. In flight (`Vulkan-ce621370…`), the plan's ranges fell only from 1.13 to 0.82 ms, while the launch thread's `QueueWorld` rose from 1.76 to 2.14 ms and `StageGate` from 1.63 to 2.01 ms. The planet-hold frame went from 5.5 to 5.8 ms. On this box the workers take CPU from the launch thread, so parallelising per-packet work does not shorten the frame. Batched pool rents and a per-thread layout memo were part of the same trial and were reverted with it.

**Where the time can come from.**
- **Shared per-cell constants.** Write one block per cell and layout instead of one per part (about 12× fewer). Native must then accept repeated object spans: `queue_world_recipes` requires `object_offset == cursor`, and old cells, the indirect plan and the GPU object upload assume one span per draw.
- **GPU-resident voxel cells.** Like the resident GPU scene for grids: cells change only when the clipmap changes, so steady frames would send no voxel packets. This needs camera-relative transforms on the GPU and GPU culling of cells.

### Resident voxel cells (first stage), 2026-12-14

Voxel shaders (triplanar material arrays, spherize) cannot join the GPU-opaque indirect families. The first stage therefore follows the old-cells pattern:
- Native keeps each cell's parts (recipe and layout, `sevk_voxel_cells_queue` commits). It writes the object constants from a registered layout (`sevk_voxel_layout`).
- Native appends the draws in the cell-emission job, after the queued world.
- Managed keeps the per-cell cull, cascades, foliage and visibility. It sends one 128-byte record per drawn cell.
- A cell recommits when it is applied, when the material group version changes, or when a part recipe dies.
- A record for a cell that is missing, or whose recipe is no longer alive, draws nothing and counts as stale.

GPU culling of cells can later run on top of this table.

**Tests.** `VoxelGpuTests` compares resident pixels with the packet path, and they match exactly for:
- single, triple and scaled-LOD materials
- shadows, dither and spherize

It also checks the counters, that a cell needs no recommit, and that a removed cell draws nothing. `WorldPassGpuTests`, `EnvironmentGpuTests` and `GpuSceneLiveTests` (183 checks) pass.

**Flight** (`Vulkan-0a638efa…`, CPU detail; before = `Vulkan-ce621370…` and the 2026-12-14 breakdown above):

| per frame | before | resident |
|---|---|---|
| planet-hold frame | 5.5 ms | 3.77 ms |
| planet-hold `StageGate` | 1.63 ms | 0.16 ms |
| planet-hold `VoxelsAndBillboards` | 1.87 ms | 0.77 ms |
| planet-500 frame | 7.4 ms | 5.33 ms |
| planet-1500 frame | 15.4 ms | 11.9 ms |
| planet-1500 `VoxelEmit` | 4.82 ms | 3.74 ms |
| planet-1500 `StageGate` | 3.55 ms | 0.23 ms |
| rock-hold frame | 3.2 ms | 3.03 ms |

**Counters** (`VoxelCells` per leg, `Vulkan-563b5b3f…`):
- Native draws match the parts managed recorded, to within one frame's worth at the leg boundaries.
- Stale parts: 0 on every leg.
- Commits: 0 while holding, 27,444 at 500 m/s, 18,593 at 1500 m/s.

**Pixels.**
- Same-process paused off/on/off (`Compare-GpuOwnership.ps1 -Property VoxelResidentEnabled`, `Vulkan-e7ebee15…`): 446 changed channel values for resident against 207 for the control.
- Flight planet-hold off/on/off (`SE_VULKAN_FLIGHT_RESIDENT_AB=1`, `Vulkan-83e484c7…`): 881 pixels over 8 levels for resident against 7,035 for off/off. Every difference is in the sky (clouds) or on the moving HUD marker.

**Foliage at 1500 m/s.** The flight's `fol` column rose from about 2.3 s to 4.3 s per leg with the same number of `Generate` calls. The first foliage upload of a frame joins the previous launch (`BeforeResourceChange`). `Draw` now reaches that join earlier, so the wait moved into the foliage timer. The frame itself fell by 3.5 ms.

**Foliage batching** (`Vulkan-5b06aeef…`):
- Measured cause: each grass stream upload or removal was a plain native `call()`. A plain call waits for the in-flight recording and joins the cell-emission job (now larger, since it writes voxel constants), then creates a staging buffer and two mesh buffers.
- At 1500 m/s, `VoxelFoliageUpload` was 2.79 ms per frame over 3.9 `Generate` calls. Point generation itself (`VoxelFoliagePrepare`, parallel) was 0.17 ms.
- `sevk_apply_foliage` is deferrable, so a capturing stage A queues it and stage B replays it in issue order with `sevk_queue_foliage`. It also uses the voxel mesh batch's shared staging and geometry pages.
- Result at 1500 m/s: `VoxelEmit` 3.97 → 1.39 ms, frame 12.4 → 9.5 ms, p50 9.65 → 6.62 ms. `EnvironmentGpuTests` checks that batched streams draw the same pixels as single uploads, and that one batch uploads and removes.
- **Cell commits did not move:** `VoxelCommit` stays at about 0.5 ms per frame (57 µs per cell), with 11.7 ms in a clipmap burst, after batching recipe registration.

### Slow frames at 1500 m/s, 2026-12-14

Two kinds (`Vulkan-5b06aeef…`, per-present rows):
- **Clipmap bursts:** 32 frames over 50 ms, 2.44 s in all.
  - The voxel `Update` takes 46–52 ms; native mesh upload alone takes 22–38 ms of that.
  - The voxel `Draw` that follows takes about 36 ms, mostly cell commits.
- **GPU-scene republications:** about 140 ms each. There were 3 at 1500 m/s (`PlaceNewFamily` ×2, `PlaceNoSourceRows` ×1) and one during the planet hold. The render thread waits in `BuildJoin` while `NativePassPublication` runs.

**Native per-part costs** (`VoxelCells` timers, `Vulkan-20a02a39…`, 243,000 parts in the leg):

| step | per part |
|---|---|
| upload | 2.0 µs |
| removal | 1.7 µs (invalidation 1.45 µs of it) |
| recipe validation | 0.8 µs |
| recipe publication | 2.0 µs |

Publication and invalidation are dependency bookkeeping: about 9 hash-set inserts and erases per recipe, several of them in sets shared by every recipe of a material group. The managed calls also wait about 0.45 s (mesh batch) and 0.1 s (recipes) per leg to enter native code, since both are plain calls.

**Fix:** swap-remove dependency buckets (`RecipeBucket`). Each recipe keeps its bucket pointer and slot, and a bucket is erased once empty. Results (`Vulkan-940baf8a…`):
- publication 475 → 146 ms, invalidation 354 → 142 ms
- frames over 50 ms 37 → 23 (2.76 → 1.72 s), p99 60 → 49 ms
- `VoxelGpuTests`, `WorldPassGpuTests`, `EnvironmentGpuTests` and `GpuSceneLiveTests` (183) pass

### Stage-B recipe registration, 2026-12-14

Resident cell commits carry part definitions (`SevkVoxelDefinedPart`) and `sevk_voxel_cells_queue_defined` registers what the cells lack. The scene call runs while a released recording may still record: registration only fills a new or retired recipe slot and adds dependency rows, and the recorder's serial revalidation takes `recipe_mutex` as registration does. `VoxelGpuTests` adds 7 checks (same pixels as the packet path, an unchanged definition keeps its recipe, a changed one registers anew); the voxel, world-pass, environment and live GPU-scene (183) suites pass under validation.

Paired flight, same build, toggle only (`SE_VULKAN_VOXEL_DEFINED_COMMITS`):

| planet-1500 | off (`Vulkan-0dcb8aa9…`) | on (`Vulkan-ef8fb59e…`) |
|---|---|---|
| frames over 50 ms | 23 | 8 |
| time in them | 1.75 s | 0.80 s |
| p99 | 49.9 ms | 36.3 ms |
| p50 | 6.50 ms | 6.53 ms |
| stale parts | 0 | 0 |

The off run matches the earlier bucket run (`Vulkan-940baf8a…`, 23 frames, 1.72 s). One pair only. Making the mesh batch deferrable as well was dropped: its uploads would land after the stage-B commit that registers recipes on those meshes.

**Next, not done:**
- **Mesh batch.** Done below (deferred mesh batches).
- **GPU-scene republication.** Place new families in place, and reclaim source rows: rows are appended but never freed, and `PlaceNoSourceRows` follows.

### Deferred voxel mesh batches, 2026-12-14

`sevk_apply_voxel_meshes_deferred` queues a frame's mesh batch behind an in-flight recording (`call_deferrable`, lists copied, vertex and index memory not). Managed geometry carries its batch sequence; disposal holds it until `sevk_voxel_meshes_applied` reports that sequence. A defined cell commit that finds a mesh missing calls `wait_for_recording_end()`, which applies the queued calls, then registers. `VoxelGpuTests` adds a check that a batch with no recording in flight applies at once and releases its geometry; the voxel (96), world-pass, environment and live GPU-scene (183) suites pass under validation.

Paired flight, toggle only (`SE_VULKAN_VOXEL_DEFERRED_MESHES`):

| planet-1500 | off (`Vulkan-1bcf9cef…`) | on (`Vulkan-303cc2f5…`) |
|---|---|---|
| voxel update (build thread) | 2.73 s | 1.86 s |
| managed native-upload time | 1.17 s | 0 |
| frames over 50 ms | 10 | 6 |
| time in them | 0.97 s | 0.67 s |
| GPU-scene republications | 4 | 3 |
| fps / p50 / p99 | 113.2 / 6.54 / 37.5 ms | 116.2 / 6.51 / 36.5 ms |
| commit waits for a queued mesh | — | 10 (15 ms) |
| stale parts, held geometry at the end | 0, 0 | 0, 0 |

Most of the remaining slow time is GPU-scene republication (about 150 ms each; the run-to-run count differs, 3 against 4, so the slow-ms row is partly that). The off run's 10 frames over 50 ms match the stage-B registration run (8). One pair only.

### Cheaper GPU-scene publications, 2026-12-14

Why the remaining publications happen (1500 m/s): a model family's first actor (`PlaceNewFamily`, 5 of 8 in the last flights) or a full source table (`PlaceNoSourceRows`; rows are appended and never reclaimed). Families register lazily with their first actor, so they cannot be published ahead; placing a new family in place means growing the published family, part, role-part, batch, range, group and stock tables, a project of its own. This round makes each publication cheaper instead.

Paired flight, toggle only (`SE_VULKAN_GPU_OPAQUE_BATCH_FILLS`), 4 publications in each run:

| per publication | off (`Vulkan-14cc9140…`) | on (`Vulkan-c8e1b569…`) |
|---|---|---|
| total | 136.2 ms | 124.1 ms |
| registry snapshot and tables | 34.8 ms | 33.3 ms |
| initialization | 61.3 ms | 54.0 ms |
| of which buffers | 41.8 ms | 35.6 ms (the one fill submission: 18.8 ms) |
| stock publication | 5.9 ms | 6.0 ms |
| idle wait | 0 | 0 |

The batched fill still waits about 19 ms, mostly for the GPU to finish work queued before it; about 31 ms per publication is outside the timed scopes, including two waits for the last submission (`wait(next_completion)`). Frames over 50 ms at 1500 m/s were 6 (on) and 11 (off), slow time 0.63 and 0.93 s; one pair, and publications vary run to run. The snapshot change has no toggle; the snapshot measured 44 ms per publication in the previous flight (`Vulkan-303cc2f5…`) and 33–35 ms here.

`GpuOpaqueStockRaster` fails "GPU-selected OLD 0 stock color/UV/normal matches original pixels slot 3" after 22 checks with this change, with the fills unbatched, and on the committed native code (38f2ff2), so it predates this round; not investigated. The native opaque reference (137,187 checks, zero validation errors, device-local on and off), the registry tests (53), and the voxel, world-pass, environment and live GPU-scene (183) suites pass.

**Next, not done:** record the zero-fills into the next frame instead of an immediate submission, and drop the publication's full GPU waits where the old topology's slots are already idle; reclaim source rows; place new families in place.

**Still open** (after foliage batching, the dependency buckets, stage-B registration and deferred mesh batches above). At 1500 m/s, frames over 50 ms add up to about 0.7 s, mostly GPU-scene republications, (DX11: 6.5 s), and the median frame is 6.5 ms. DX11 holds the planet at a 1.1 ms median.
