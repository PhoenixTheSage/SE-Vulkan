# Voxel draw-index prototype (2026-12-18)

**Status (2026-12-19): the bindless follow-up below is the default.** `SE_VULKAN_VOXEL_BINDLESS=0`
turns it off (per-draw path, or this prototype with `SE_VULKAN_VOXEL_INDEXED=1`);
`SE_VULKAN_VOXEL_INDEXED=0` turns every voxel twin off. Native and the plugin read the same rule.
This prototype on its own stays opt-in. Vulkan only; DX11 cannot do this (see "DX11 and Anomaly"
below).

## What it does

Every voxel G-buffer draw used to rebind the material set with its own dynamic offset (binding 2,
the 144-byte `Object` block) and issue one `vkCmdDrawIndexed`. The prototype gives the stock
voxel G-buffer pipelines (20 single-material, 21 three-material, every quality tier) a twin
whose shaders read the block from the frame's object buffer by index:

- **Shader.** `VoxelIndexedShaderAdapter` (contract `VoxelIndexedObjects-1`) rewrites the
  installed stock source. `cbuffer Object : register(b2)` becomes a `ByteAddressBuffer` at
  set 3, binding 128 (the `t` register band the metadata reader maps), loaded into the same
  `static ObjectConstants object_` the material code reads. The vertex stage takes the byte
  offset from `SV_InstanceID` (Vulkan `InstanceIndex`, which includes `firstInstance`) times
  16 and passes it to the pixel stage as a flat varying. `Verify` checks the reflected stock
  block (size and every field offset) before a twin is built.
- **Pipelines.** `sevk_set_world_voxel_indexed` builds the twin, and its early-depth twin,
  against a four-set layout whose set 0 is the world material layout. Set 0 stays compatible,
  so the per-draw path and the twin share bound material sets. Velocity pipelines (DLSS or
  Anomaly motion) and guest-owned voxel pipelines keep the per-draw path.
- **Emission** (on the cell-emission job). Within windows of `SE_VULKAN_VOXEL_INDEXED_WINDOW`
  records (default 0: off, submission order kept), parts are grouped stably by pipeline,
  dither state, material and geometry buffer. Windows stay near to far, so early depth still
  rejects most of the triplanar shading. The parallel fill writes each draw's indirect command
  (`firstInstance` = object offset / 16); a serial backward pass then finds the end of the run
  each draw can join.
- **Recording.** In the main G-buffer, consecutive selected draws of one run with the same
  material set become one `vkCmdDrawIndexedIndirect`: one pipeline bind, one set-0 bind and
  one set-3 bind per run. Cascades, probes and spot shadows keep the per-draw path.

The voxel cell stats (`SevkVoxelCellStats`, now 192 bytes) count indirect runs and the draws
they covered; the recording report (`SE_VULKAN_RECORD_TIMING`) adds `voxel indexed runs`,
`voxel indexed draws` and `voxel indexed fallbacks`.

## Verification

- `Tests/GpuOpaqueStockShaders -- <Content/Shaders> --voxel-indexed`: all 12 twin stages
  (20 and 21, three quality tiers, vertex and pixel) compile from the installed source. Each
  reads set 3 binding 128, no longer binds the `Object` block, adds no set-0 resource the stock
  module lacks, and carries the flat `SEVK_OBJECT` varying.
- `Tests/VoxelGpuTests` with `SE_VULKAN_VOXEL_INDEXED=1`, under Khronos core and sync
  validation (zero errors): resident cells draw through the twins while packets keep the
  per-draw path, so every resident-against-packet exact-pixel check compares the two paths
  (single and three-material, dithering, LOD scale, spherization, all quality tiers). Three
  cells of one material merge into one run of three draws, with the per-draw packets' exact
  pixels. With the variable unset the lane passes unchanged.
- CTest: all suites pass (the window and Reflex suites need `VK_LAYER_PATH` set to the
  private validation layer, as before).

## Measurement

Pertam, `SE_VULKAN_FLIGHT_LEGS=planet-1500`, `-ProductRenderingDefaults -Uncapped`, with
`SE_VULKAN_RECORD_TIMING` in every run (both arms carry its cost). Interleaved runs, one DLL
per batch. Recording-thread times are per frame.

**Batch 1: window grouping on (32 records), serial run-table build**

| | on | off | on | off |
|---|---|---|---|---|
| p50 frame | 2.87 ms | 2.82 ms | 3.01 ms | 2.51 ms |
| Average fps | 265 | 275 | 255 | 309 |
| Indirect runs / voxel draws merged | 32 / 2,674 | — | 30 / 2,648 | — |
| Old-main worker wait | 60 µs | 123 µs | 61 µs | 120 µs |
| Cell emission job | 662 µs | 375 µs | 689 µs | 356 µs |
| Recording wait on that job | 816 µs | 411 µs | 855 µs | 381 µs |

Merging worked: about 88 draws per indirect draw, and the recording thread's wait on the
old-main workers halved. But grouping (about +240 µs) and the serial command build (about
+75 µs) ran on the cell-emission job, which the recording thread joins, and that wait grew
more than recording shrank.

**Batch 2: grouping off, commands written by the parallel fill**

| | off | on | off | on |
|---|---|---|---|---|
| p50 frame | 2.68 ms | 2.69 ms | 2.49 ms | 2.63 ms |
| Average fps | 290 | 290 | 308 | 293 |
| Indirect runs / voxel draws merged | — | 453 / 2,653 | — | 478 / 2,713 |
| Old-main worker wait | 115 µs | 60 µs | 108 µs | 60 µs |
| Cell emission job | 382 µs | 476 µs | 360 µs | 461 µs |
| Recording wait on that job | 414 µs | 530 µs | 386 µs | 518 µs |

In submission order a run averages about six draws: neighbouring cells change material too
often. Recording still saves about 55 µs, and the emission job still costs about 100 µs more
(the fill dereferences every mesh again, and the run pass is serial). The p50 is no better
(2.69/2.63 against 2.68/2.49 ms).

**Verdict.** The prototype does not pay off in this scene, so it stays opt-in. The draw-call
reduction is real, but on this path recording is not where the frame waits. That is the third
time a draw-call reduction alone has failed to improve the whole frame (see
`PERFORMANCE_STRUCTURAL_PLAN.md`). The work moved onto the emission job, which is on the
critical path. To pay off, the commands must cost nothing per frame:

1. Keep each committed cell part's command (index count, first index, vertex offset) resident
   at commit time, and patch only `firstInstance` per frame, or address objects by record index
   so the commands never change.
2. Bindless voxel materials (material index in the object block, texture arrays in one
   descriptor set), so a run is no longer cut at every material change. Front-to-back order
   would then survive with runs of hundreds of draws, without window grouping.
3. With both, the voxel G-buffer becomes one `vkCmdDrawIndexedIndirectCount` per phase, and
   GPU culling of voxel cells (the GPU-opaque path's model) becomes possible.

## Follow-up: resident commands with bindless materials (2026-12-19)

Opt-in: `SE_VULKAN_VOXEL_BINDLESS=1` (native at device creation, plugin at start; it implies the
twins). Unlike the prototype, this one pays off.

**What changed.**

- **Resident per-part commands.** A voxel recipe's indirect command (index count, first index,
  vertex offset in its geometry pages, and its pages) is built when the recipe validates
  (`brief_recipe`) and stored in the compact recipe brief that every emission already reads.
  Emission no longer dereferences meshes; it copies that command and fills in `firstInstance`.
- **Bindless voxel materials.** Each voxel material group (one per material triple, with its own
  three texture arrays and 30,720-byte `VoxelMaterialsConstants` block) takes one of 128 slots.
  The twin's shaders (contract `VoxelResidentMaterials-3`) read the group's arrays from set 3
  binding 129 (`slot * 3 + role`; the stock Low arrays are the same arrays) and its constants from
  set 3 binding 6, an array of 128 uniform blocks whose entry k is the 30,720 bytes at `k * 30720`
  of one buffer (contract -1 read them from a `ByteAddressBuffer` at binding 130; see the
  uniform-buffer follow-up below). `firstInstance` carries the object offset / 16 in its low 24 bits
  and the slot in its high 8 bits. Each world slot keeps its own set and constants copy, refreshed
  at prepare when a group or array changes (host copies, never a read of mapped memory).
- **Main view leaves the per-draw machinery.** A main-view record whose parts are all live and
  resident takes positions in a bucket per (pipeline, undithered, geometry page) during the
  serial list pass, in record order, so each bucket stays near to far. The parallel fill copies
  its parts' commands there and marks their draws outside main (4096). Those draws keep feeding
  cascades, probes and spot shadows, but they drop out of the main selection, the OLD main entry
  lists and the main recording. Phase 0 starts with one `vkCmdDrawIndexedIndirect` per bucket
  (about 9 a frame), undithered buckets first. Material changes no longer cut a draw.
- **Fallbacks.** A frame with any velocity pipeline (DLSS or Anomaly motion) keeps the per-draw
  path; so does a record with a stale or non-resident part, or once all 128 slots are taken. A G-buffer
  pass that does not match the twins records the same parts through the per-draw path
  (`voxel resident fallbacks`; zero in every run).

**Verification.**

- `Tests/GpuOpaqueStockShaders -- <Content/Shaders> --voxel-resident`: all 12 bindless twin
  stages compile from the installed source. They read set 3 bindings 128, 129 and 130, carry flat
  `SEVK_OBJECT` and `SEVK_GROUP` varyings, and the pixel stages no longer read set 0's binding 6 or
  138-143.
- `Tests/VoxelGpuTests` with `SE_VULKAN_VOXEL_BINDLESS=1`, under Khronos core and sync
  validation (zero errors, 109 checks). Every resident-against-packet exact-pixel check now
  compares the bindless path with the per-draw path. Three cells from two material groups draw in
  one indirect call and match the per-draw packets' exact pixels. The lane also passes with
  `SE_VULKAN_VOXEL_INDEXED=1` (103 checks) and with neither set (96).

**Measurement** (same setup as above, interleaved, one DLL):

| | on | off | on | off |
|---|---|---|---|---|
| p50 frame | 2.60 ms | 2.62 ms | 2.48 ms | 2.61 ms |
| Average fps | 294 | 293 | 310 | 298 |
| Resident parts / indirect calls | 2,703 / 9.5 | — | 2,648 / 9.3 | — |
| Recording thread, all laps | 1.81 ms | 2.07 ms | 1.76 ms | 2.07 ms |
| Old-main worker wait | 0 | 114 µs | 0 | 111 µs |
| Old-main entry build | 2 µs | 36 µs | 2 µs | 35 µs |
| G-buffer counters lap | 7 µs | 93 µs | 7 µs | 90 µs |
| Cell emission job | 421 µs | 426 µs | 430 µs | 429 µs |
| Recording wait on that job | 512 µs | 469 µs | 506 µs | 473 µs |
| Cascades lap | 137 µs | 99 µs | 133 µs | 101 µs |

The recording thread spends about 0.28 ms less per frame, and p50 improves by about 0.08 ms on
average (both pairs favour on). The job wait grew about 40 µs (the list pass assigns bucket
positions; the job itself is unchanged), and the cascades lap grew about 35 µs. The phase-0 voxel
recording that ran on workers alongside the cascades is gone, so the cascade join now absorbs a wait
the old-main join used to take. GPU time was not measured in this batch. The draw order within each
bucket is the prototype's submission order, and the twin reads the same constants, so GPU work
should be unchanged apart from bindless sampling.

A first batch was discarded. Its off arm set the new variable's original name,
`SE_VULKAN_VOXEL_RESIDENT`, to 0, which already turns off resident voxel cells
(`VulkanVoxels.ResidentEnabled`). Both off runs then crashed on the old packet path ("invalid world
draw/pipeline/geometry/constants", the failure last seen on 2026-12-14 with that setting). The new
switch was renamed and the batch rerun with the off arm unset.

**Default checks (2026-12-19, later the same day).**

- **Velocity fallback.** `Tests/GuestDepthGpuTests --voxel-owners-only` with
  `SE_VULKAN_VOXEL_BINDLESS=1` (52 checks, zero validation errors):
  - On a stock frame, a resident cell draws through the bindless main view with the packet's
    exact colour and motion.
  - With a velocity-aware voxel owner registered, the same cell falls back to the per-draw path
    (no indirect draws) and matches the owner's colour and motion.
  - After unregistering, the cell returns to the bindless view. This check found a bug:
    Anomaly's stock-restore generation rebuilds pipelines 20/21 without their draw-index twins, so
    resident cells stayed per-draw until the next quality switch. The indexed prototype had the
    same bug. Native now keeps the last twin modules (`init_world_voxel_indexed`) and reinstalls
    them when a stock-restore geometry generation activates (`restore_voxel_twin`).
  - The lane passes in all modes: 37 checks with the indexed prototype, 37 with neither set.
- **Quality tiers.** `Tests/VoxelGpuTests` (122 checks with the variable set) switches Low →
  Normal → High. Each tier installs its own bindless twins ("tier N resident active"), two material
  groups draw in one call with that tier's per-draw pixels, and returning to High restores the
  first frame's pixels.
- **Slots.** A new `voxel bindless groups` counter in the recording report shows **1** group in
  use across Pertam and the asteroid field: every voxel material shares one atlas group, so the
  128-slot limit is not a practical concern in stock content.
- **GPU-timed batch.** Interleaved runs flew rock-hold, rock-150, rock-600 and then planet-1500,
  with `SE_VULKAN_GPU_PASS_TIMING` and `SE_VULKAN_RECORD_TIMING` on planet-1500:

| | on | off | on | off |
|---|---|---|---|---|
| planet-1500 p50 | 2.61 ms | 2.97 ms | 2.65 ms | 2.94 ms |
| GPU frame (planet-1500) | 1.576 ms | 1.491 ms | 1.574 ms | 1.488 ms |
| GPU "gbuffer voxels" mark | 0.642 ms | 0.565 ms | — | — |
| Vertex / fragment invocations (main geometry) | 379k / 1.286M | 388k / 1.282M | | |
| Recording-thread laps | 1.85 ms | 2.60 ms | 1.85 ms | 2.55 ms |
| rock-hold p50 | 2.78 | 2.78 | 2.79 | 2.77 |
| rock-150 p50 | 1.83 | 1.83 | 1.81 | 1.81 |
| rock-600 p50 | 1.73 | 1.79 | 1.77 | 1.82 |

GPU timing makes the recording thread slower in both arms, which widens the CPU gap: 0.7 ms
here against 0.28 ms without GPU timing. The asteroid legs are neutral to slightly better. The
cost: **the GPU frame grows about 0.085 ms (6%)**, all of it in the voxel G-buffer, with the same
geometry (vertex and fragment invocations match). So the bindless twin's shading costs more. The
likely cause is that the 30 KB material block moved from a uniform buffer (cbuffer `b6`) to a
`ByteAddressBuffer`, so every triplanar material read leaves the constant path. Not confirmed.
CPU-bound frames (this planet flight) win; GPU-bound frames (planet hold, about 1.6 ms GPU-bound)
would lose about 0.08 ms.

**Verdict.** It stays opt-in until the GPU cost is understood.

### Uniform-buffer follow-up (2026-12-19)

The constants now bind as `ConstantBuffer<SevkVoxelMaterialBlock> sevk_voxel_materials[128]` at
set 3 binding 6 (the `b` register band the reflection check requires; binding 130 is in the `t`
band and was refused). Each entry is the stock `TriplanarMaterialConstants` array unchanged, so
the shader reads it with the stock cbuffer packing instead of hand-written loads. Native writes
128 descriptors over one buffer (30,720 is a multiple of every allowed
`minUniformBufferOffsetAlignment`). The device must offer `shaderUniformBufferArrayDynamicIndexing`
and room for 144 uniform buffers per stage, or the path stays off. The contract moved to
`VoxelResidentMaterials-3`: the shader cache's input index keys on the contract, not the adapter
code, so an adapter change needs a new contract name (-2 was burned by a refused build in the cache).

Checks, all under Khronos validation with zero errors: `Tests/VoxelGpuTests` 122 checks (two
groups in one call, three tiers, exact per-draw pixels), `Tests/GuestDepthGpuTests
--voxel-owners-only` 52 checks, `Tests/GpuOpaqueStockShaders --voxel-resident` 12 stages; indexed
mode 103 and 37.

Second GPU-timed interleaved batch, same flight:

| | on | off | on | off |
|---|---|---|---|---|
| planet-1500 p50 | 2.59 ms | 3.05 ms | 2.55 ms | 2.86 ms |
| GPU frame (planet-1500) | 1.566 ms | 1.489 ms | 1.541 ms | 1.486 ms |
| GPU "gbuffer voxels" mark | 0.631 ms | 0.563 ms | 0.608 ms | 0.561 ms |
| Fragment invocations (main geometry) | 1.279M | 1.265M | 1.234M | 1.285M |
| Recording-thread laps | 1.87 ms | 2.60 ms | 1.84 ms | 2.61 ms |

The GPU gap shrank from about 0.085 to about 0.066 ms (voxel mark +0.058 against +0.078), so the
constants path explains roughly a quarter of it. Most of the cost is elsewhere. Untested suspects,
in order: the pixel stage now reads the 144-byte Object block from a storage buffer
(`sevk_voxel_object(input.sevk_object_at)`) where stock reads a dynamic uniform buffer; the texture
arrays are indexed through the 384-entry descriptor array; the resident buckets draw in a
different order from the per-draw path. The indexed prototype shares the first suspect but not
the other two, so a GPU-timed indexed-against-off pair would separate them.

### Splitting the GPU cost: indexed against off (2026-12-19)

The same flight with the indexed prototype (object block from the storage buffer, stock per-draw
materials and draw order) against off:

| | indexed | off | indexed | off |
|---|---|---|---|---|
| planet-1500 p50 | 2.78 ms | 2.99 ms | 2.79 ms | 2.92 ms |
| GPU frame | 1.518 ms | 1.487 ms | 1.521 ms | 1.487 ms |
| GPU "gbuffer voxels" mark | 0.589 ms | 0.562 ms | 0.587 ms | 0.561 ms |
| Recording-thread laps | 2.33 ms | 2.60 ms | 2.31 ms | 2.55 ms |

The storage-buffer object read costs about 0.026 ms of the bindless path's 0.058 ms. The other
0.03 ms comes from the 384-entry texture descriptor array or the bucket draw order; the batch does
not separate those two.

**Verdict: default.** In CPU-bound frames, which is the normal case for SE at high frame rates, the
frame follows the render thread. Bindless takes 0.3-0.5 ms off it (p50 2.55-2.59 against
2.86-3.05 ms), while the GPU frame (about 1.55 ms) keeps about 1 ms of headroom, so the extra
0.06 ms of GPU time is not felt. GPU-bound frames (low planet hover, 4K without upscaling, weaker
GPUs) pay about 0.06 ms, about 4%.

### Velocity frames and velocity voxel owners (2026-12-19)

Before this, any velocity pipeline turned the resident path off for the whole frame, so DLSS or
Anomaly motion vectors (which install velocity G-buffer owners) cancelled the gain. Two cases:

- **Velocity pipelines elsewhere** (grids, characters; voxels stock). The stock twins write three
  targets and `dynamicRenderingUnusedAttachments` lets them draw in the four-target velocity pass,
  as the stock voxel pipelines already do. Voxel motion stays the cleared value, as on DX11 without
  a voxel owner. Only the guards changed.
- **A pack's velocity voxel owner** (20 or 21). The plugin compiles a bindless twin of the owner's
  own source with each owner generation (module ids 10912-10915, native owner capability 128).
  Native builds it onto the owner's candidate pipeline, so activation installs owner and twin
  together, and a stock restore reinstalls the stock twin. The velocity twin (contract
  `VoxelResidentVelocity-1`) keeps Anomaly's velocity math unchanged. The per-draw path's
  `AnomalyPrevRow0-2` / `AnomalyHasPrevWorld` come from each draw's currToPrev in b0 space2; the twin
  instead gets one frame entry (`AnomalyHasPrevWorld` = the frame's motion history) and derives
  Prev * Invert(Curr) per part. It uses the current Object block and last frame's block at the same
  offset (set 3 binding 131, the previous slot's object buffer; the matching-signature rule keeps
  offsets stable). Anomaly's patched vertex stage takes `SV_InstanceID` for its instanced branch.
  The twin renames that parameter for its packing, and its other reads become 0, which is what
  per-draw voxel draws see.
- Non-velocity voxel owners get the same twin (bindless contract), so any pack that owns the voxel
  G-buffer keeps the resident path.

`Tests/GuestDepthGpuTests --voxel-owners-only` (61 checks, default mode) covers both cases. A velocity
voxel owner keeps 4 indirect draws with the owner's material and the analytic camera-only motion
(the same -1.0664 value as per-draw). A stock twin on 21 in a velocity frame matches the per-draw
pixels and motion exactly.

**In game with motion vectors on (DLSS Quality through Anomaly, 2026-12-19).** The same flight,
bindless (default) against `SE_VULKAN_VOXEL_BINDLESS=0`, four interleaved runs. DLSS reached
`NGX evaluating`, object-motion replay drew about 28 draws a frame in every run, and bindless held
with 9.6 resident calls a frame and no fallbacks:

| | bindless | off | bindless | off |
|---|---|---|---|---|
| planet-1500 p50 | 5.197 ms | 5.817 ms | 5.191 ms | 5.805 ms |
| planet-1500 mean | 6.354 ms | 6.945 ms | 6.381 ms | 6.965 ms |
| Recording-thread laps | 4.81 ms | 5.41 ms | 4.82 ms | 5.39 ms |
| GPU frame | 1.611 ms | 1.564 ms | 1.614 ms | 1.565 ms |
| GPU "gbuffer voxels" mark | 0.363 ms | 0.319 ms | 0.365 ms | 0.316 ms |

Bindless takes 0.61 ms (10.6%) off the frame, more than without motion vectors (0.3-0.5 ms),
because the per-draw path also writes per-draw velocity constants. The GPU cost is about 0.047 ms.

The same runs show where motion vectors cost CPU time. Frames take about twice as long as without
DLSS (p50 about 5.2 ms against 2.6 ms). Almost all of that is the `object motion` lap
(`prepare_world_history` + `render_object_motion`): 2.45-2.66 ms a frame for about 28 motion draws,
against 0.003 ms with DLSS off. Bindless does not cause it (it is 2.45-2.47 ms with bindless off).
Tonemap (+0.13 ms) and Anomaly's early products (+0.06 ms) add the rest. Fixed on 2026-12-20 (the lap is now 0.14 ms): see `Performance-2026-12-20-DlssMotionReplay.md`. Harness:
`Run-Isolated.ps1 -BenchmarkAnomaly <dll> -AnomalyProject <repo> -HudDlssProject <repo>
-BenchmarkDlss <dll>`.

Still to do: `vkCmdDrawIndexedIndirectCount` with GPU culling of resident parts, which would also
take cascades off the per-draw path; and closing the remaining 0.06 ms (object block through a
uniform path, or texture-array indexing).

## Stress scenes

The test bed is a CPU top-end check, not a stress scene: one planet, a few asteroids, a few
small grids. For heavier scenes:

- **Many voxels (several planets, asteroid fields, heavily mined terrain).** Voxel draws grow
  with visible cells, so per-draw recording grows with them, and this is the case the
  prototype targets. The old-main wait it removes (about 60 µs at 2,650 voxel draws) scales
  roughly linearly. The emission overhead scales too, though, so the crossover needs the
  resident commands above. Bindless materials matter more here: asteroid fields mix many
  materials, so material-cut runs get shorter, not longer. With `SE_VULKAN_VOXEL_BINDLESS` both caveats go away: emission copies
  resident commands instead of building them, and material groups no longer cut a draw. The main
  view costs about nine indirect calls however many cells are visible. What still scales with cells
  is the cell emission job, cascades, probes and spot shadows, plus the 128-slot group table.
- **High block counts, many grids.** No help. Grid blocks go through the GPU-opaque path
  (already about one indirect call per batch, GPU culled) or through native cells. Their cost
  sits on the build thread (traversal, GPU scene publication, per-part commits) and in the
  GPU-opaque cull, not in voxel recording. Their levers are in
  `PLAN-2026-10-31-GPU-DRIVEN-OPAQUE.md`.
- **Mixed (a base on a mined planet with many grids).** The voxel share benefits as above; the
  grid share is limited by the build thread. The frame waits on whichever thread is slower,
  usually the build thread with many grids, so voxel draw-index would not show up until the
  grid side is cut.
- **GPU-bound settings (4K, high voxel quality).** Neither path changes GPU work: the twin
  reads the same 144 bytes from a storage buffer instead of a uniform block, and the draw
  order is unchanged when grouping is off.

## DX11 and Anomaly

D3D11 has no multi-draw indirect, so a run still costs one `DrawIndexedInstanced` per draw; a
structured-buffer twin would only replace the per-draw object-constant update, not the draw
calls. This is a Vulkan-only feature.

Filed on Anomaly (`Docs/Extensibility.md`): the host now derives the bindless twin from a pack's
voxel G-buffer owner source itself (velocity or not), so packs need no new contract. The host
contract stays internal: set 3 bindings 6 (material constants), 128 (objects), 129 (material
arrays) and 131 (last frame's objects), and `firstInstance` packing the object offset and group
slot. A pack whose vertex stage reads `SV_InstanceID` for anything other than Anomaly's instanced
branch, or the constants in a way the adapter does not recognise, keeps the per-draw path (the
error is in `NativeBackend.VoxelOwnerTwinError`).
