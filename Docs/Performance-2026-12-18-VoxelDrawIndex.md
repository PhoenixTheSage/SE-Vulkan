# Voxel draw-index prototype (2026-12-18)

Opt-in: `SE_VULKAN_VOXEL_INDEXED=1` (read by native at device creation and by the plugin at start).
Vulkan only; DX11 cannot do this (see "DX11 and Anomaly" below).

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

## Stress scenes

The test bed is a CPU top-end check, not a stress scene: one planet, a few asteroids, a few
small grids. For heavier scenes:

- **Many voxels (several planets, asteroid fields, heavily mined terrain).** Voxel draws grow
  with visible cells, so per-draw recording grows with them, and this is the case the
  prototype targets. The old-main wait it removes (about 60 µs at 2,650 voxel draws) scales
  roughly linearly. The emission overhead scales too, though, so the crossover needs the
  resident commands above. Bindless materials matter more here: asteroid fields mix many
  materials, so material-cut runs get shorter, not longer.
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

Filed on Anomaly (`Docs/Extensibility.md`, `wiki/Framework-gaps.md`): a pack that replaces the
voxel G-buffer pipeline (`post.geometry`) keeps the per-draw path, because the twin contract
(Object block at set 3, binding 128, addressed by `InstanceIndex * 16`) belongs to the host.
If resident commands and bindless materials land, Anomaly would need to publish that contract
so voxel owners can opt in.
