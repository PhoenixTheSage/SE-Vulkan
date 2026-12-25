# Phase #2: asteroid rendering

The asteroid path retains the original game clipmap, CPU mesher, stitching, storage invalidation and LOD controller. Vulkan implements their actor/cell/processor interfaces and owns GPU geometry, material arrays and presentation. Phase #3 extends this path to planet streaming/spherization and environments; see [Planets.md](Planets.md).

## Scene and ownership

`VulkanVoxelProcessorProvider` supplies independent worker processors. Each copies packed `MyVertexFormatVoxelSingleData` vertices and expands local indices to uint32. Workers call no Vulkan functions. Returned native arrays transfer ownership through `MyVoxelRenderCellData`; the render owner copies and disposes them before returning from the cell update. Native packets never retain pooled game messages.

Actor binding installs the processor and emits the initial matrix event after `BindToActor`, initializing the clipmap's world-to-local camera transform. Updates receive the global camera inverse view, frustum, far distance and smooth-LOD request. Batch commits stage mesh/visibility/deletion changes until `EndBatch`, keeping old cells visible while replacements are prepared. Cell callbacks, actor IDs, visibility and main/depth suppression are preserved. Actor unload cancels the original clipmap and retires resources on the shared timeline.

Cell geometry changes are queued during the clipmap update and message replay, then sent in one `sevk_apply_voxel_meshes` call: all uploads, then all removals, with one recording wait, one cell settle, 16 MiB staging chunks with merged barriers and one collection. A part uploaded and deleted before the flush never reaches native code. Voxel parts suballocate the shared world vertex/index pages (the geometry arena) even when the world arena is off; `SE_VULKAN_VOXEL_BATCH=0` restores per-part calls and `SE_VULKAN_VOXEL_ARENA=0` standalone buffers. The harness spectator flight lane (`SE_VULKAN_SPECTATOR_FLIGHT=1`) measures streaming cost per presented frame.

With two-stage frame building, voxel mesh, material page and foliage resource changes wait for the preceding launch to hand off recording. A queued frame can still reference the previous cell geometry and materials before that handoff. Native resource calls then wait for recording and retire the resources on the GPU timeline. The voxel emit worker returns resource changes to the build owner.

LOD-scaled cell transforms become camera relative when constructing draw packets. Visible cells feed stock GBuffer, sun/local lighting, four shadow cascades and HDR composition. Stock mining notifications invalidate the original controller, generating replacement cells. Readiness callbacks remain owned by that controller; legacy `InvalidateClipmapRange` and `ClipmapsReady` switch entries are source-backed baseline no-ops.

## Stock shaders and materials

`generate-voxel-variants.py` selects eight authenticated catalog stages: TriplanarSingle and TriplanarMulti main/depth pairs. Main IDs are 20/21 and depth partners 52/53, bringing the stock material/depth count to 44. Vertices retain the stock 24-byte layout: position float3, signed material byte4, packed normal uint16x2 and signed color-shift byte4. Object constants occupy 144 bytes; the 128-entry material table occupies 30,720 bytes with a 240-byte stride. Reflection checks reject changed layouts.

Visible material triples share immutable pages of color/metal, normal/gloss and extension arrays, including both projection sides and near/far/far2 slices. Each page contains at most 42 material IDs (252 layers per role); its table retains original material indices. Color/metal and extension use sRGB; normal/gloss uses linear sampling. Tiling scales are inverted as in the original manager. Empty paths use exact vanilla generated BC7 channel patterns; missing nonempty DDS paths fail with their names.

A GPU copy pass samples source DDS textures, including mixed BCn/RGBA formats, sizes and mip counts, into **RGBA8 arrays with generated mips**. Low, Medium and High request 512, 1024 and 2048 pixels per layer, matching DX11's mip skips for the stock 2048-pixel sources. A page shares layers that reference the same texture in the same role. Frame preparation steps down by powers of two when the visible pages exceed the working budget. While the resident pages cover every visible material combination, the renderer retains their tier and reuses them as the camera moves. A texture quality change rebuilds the pages. The copy preserves material alpha. A deterministic 64×64 noise texture supplies stock material noise. Normalization views and descriptors remain alive until upload completion.

The cache targets a **512 MiB normalized-array working budget**, evicting unpinned groups by recency. Visible groups are pinned for the frame. Preloads warm source textures, and normalization waits until visible groups are known. This is not a total VRAM limit: source DDS/foliage residency, staging, deferred retirement and other resources are separate. Scene unload clears residency while retaining material definitions.

## Known issue: Extreme ("Photo mode") voxel quality is crash-safe but slow

**Status (2026-12-22):** open. Photo mode at a planet loads and stays up but runs at about **13 fps** on an RTX 5070 Ti (16 GB). It is meant for screenshots, not gameplay; High remains the recommended gameplay setting.

**Why the load is so large.** The game's own clipmap presets (`MyVoxelClipmapSettingsPresets`, shared by DX11 and Vulkan) set Extreme's asteroid LOD0 range to 4,000 cells (128 km at 32 m cells), against 3 cells (96 m) on High. Planets keep a 96 m LOD0 but grow each further LOD ×3 instead of ×2. DX11 adds no renderer-side limit: `MyRenderVoxelActor` and `MyVoxelCellComponent` draw whatever the clipmap keeps. The crashing session held 39,728 visible cells (35,464 at LOD0), 145,075 meshes and about 145,000 voxel part draws a frame, and the renderer's own buffers held **15.0 GB of a 12.8 GB VRAM budget** (8,790 allocations, almost all voxel geometry pages).

**What made it crash-safe.** Four fixed limits were hit in turn and replaced:

1. The world recipe table cap (65,536 slots) is now 2²⁰ (`max_world_recipes`, `world_recipes.inc`). Resident cells register one recipe per part; a definition change retires the cell's previous recipes (`voxel_cells.inc`), so the table no longer leaks during material rebuilds.
2. The per-frame cell draw guard (65,536) is now `max_frame_draws` (2²⁰) for resident voxel and OLD cells. The 256 MiB object upload bound still applies.
3. Buffer allocations now enable `VK_EXT_memory_budget` and ask VMA to stay within each heap's budget (`make_buffer`, `renderer.cpp`). At the VRAM budget, new geometry pages and per-frame buffers land in system memory instead of overcommitting VRAM, which is roughly what D3D11 does implicitly with the same cells. A request that still fails retries without the budget, and a required device-local buffer (for example the "Device-local scene buffers" advanced setting) falls back to any memory.
4. Buffer and image allocation failures report the request and every heap's VMA blocks, allocations and budget, so the next memory failure names what ran out.

**Why it is slow.** Once VRAM is at budget, the overflow voxel geometry is read over PCIe every frame, and about 145,000 voxel draws a frame also cost CPU recording time. Neither the fps split between those two causes nor a same-spot DX11 frame rate has been measured yet.

**Further improvement, roughly in order of payoff:**

- **16-bit voxel indices.** The processor widens the game's local indices to uint32 (see Scene and ownership). Cells under 65,536 vertices could keep uint16 indices as DX11 does, cutting voxel geometry by about a third and moving most of the overflow back into VRAM. The draw-index (vertex-pulling) shaders and the resident index path read uint32 today and would need a 16-bit variant.
- **Residency priority.** Keep near cells' geometry in VRAM and spill far LOD0 asteroid cells first, instead of first-come placement (`VK_EXT_pageable_device_local_memory` or explicit device/host pages chosen by distance).
- **Draw count.** Merge a cell's parts, or far cells, into fewer draws, or move far asteroid cells to the GPU-driven path.
- **Measure first:** a GPU/CPU split and a DX11 comparison at the same Photo-mode spot, then a fixture or harness lane that reaches Extreme cell counts. `VoxelGpuTests` stays far below these sizes.

## Evidence and remaining scope

`Tests/VoxelGpuTests` checks actual stock single/triple pixels, packed geometry, GPU normalization, BCn sampling, sRGB/alpha preservation, depth/cascade partners, dithering, LOD transforms, replacements, ownership, batching and unload. `Tests/WorldPassGpuTests` guards the existing world path. Live evidence and build results are recorded in `Validation.md` and `ShaderPassCoverage.json`.

The private Creative fixture adds a deterministic 128-voxel asteroid (seed 43191), near/middle/far views, a stock spherical mining operation, saved `.vx2` reload into a replacement actor, captures and unload. Saved-storage reload is distinct from a full game restart or full-world reload.

Timed LOD crossfades remain pending. The requested transition mode is retained, and replacements currently swap atomically. Full DX11 visual parity, large/modded material sets and live Linux acceptance remain separate gates. Pulsar reports observed voxel frames and draws, cells and LODs, mesh updates, arrays, groups, requested and resident page tiers, and resident bytes once per second in Release and Debug.
