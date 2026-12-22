# Resource caps

## Goal

Space Engineers is a sandbox. On DX11 a player can paste as many large grids and voxel maps as their hardware holds, and the renderer keeps up until memory runs out. SE-Vulkan must allow the same. Scene size is bounded only by the player's hardware: free memory and the limits the Vulkan device reports. It is never bounded by a constant chosen in this repository. The rule is `.cursor/rules/no-hard-resource-caps.mdc`.

This page is the audit of fixed limits in the Vulkan renderer: what each one is, what hits it, and whether it is fine or still has to be lifted. Update it when a limit is added, lifted or reclassified.

## Classes

- **Lifted**: was a fixed constant; now follows the device. Past the device limit it refuses safely (see the safety nets below).
- **Device-bound**: comes from a queried Vulkan limit or from memory. Fine.
- **DX11 parity**: the same limit exists in Keen's DX11 renderer (checked in the decompiled `VRage.Render11`). Fine, unless DX11 degrades gracefully where Vulkan throws.
- **Contract**: an ABI, shader-layout or input-validation check, not a scene-size limit. Fine.
- **To lift**: a fixed limit that scene size can reach. Avoidable. Listed by priority.

## Incident: 2026-12-22, pasted 65k-block grid

Pasting a 65k-block grid crashed the render thread in `QueueGpuSceneFrame`:

```
invalid/admission-disabled opaque reference configuration: actors=7445, families=1459, parts=37263,
views=31, references=1056064, draws=97752, batches=20155, textures=833
```

The resident GPU opaque scene sized its reference table for the worst case: every part in every view (31 views, because the grid's spotlights add two shadow views each). That needed 1,056,064 rows of 128 bytes. The ceiling was `gpu_opaque::storage_range` = 128 MiB, the Vulkan *minimum* `maxStorageBufferRange`, so at most 1,048,575 rows. On top of that the GPU scene had fixed limits of 8192 actors, 8192 families and 65535 parts. The next paste of the same grid would have hit the part limit.

DX11 has none of these limits.

## The GPU opaque scene (lifted)

| Limit | Before | Now |
| --- | --- | --- |
| One GPU-scene binding (references, stock objects, arguments, groups, selections, sources, appearances) | 128 MiB constant | `gpu_opaque::binding_range(maxStorageBufferRange)`, kept below 4 GiB so 32-bit byte offsets in the shaders stay exact |
| Reference rows | 1,048,575 | binding range / 128 (about 33.5 million on a 4 GiB-range device) |
| Actors | 8192 | follows the selection table (actors × views × 16 B) |
| Families | 8192 | follows its tables |
| Parts | 65535 | follows the group table (parts × views × 24 B) |
| Batches | 65535 | follows the count table |
| Spare slots | live + spares ≤ 8192 | live / 4 by default (the env override is clamped to live / 2) |
| Resident source stream | 128 MiB | binding range |
| Appearance arena | 128 MiB | binding range |

Every opaque buffer is checked against the binding range when it is made (`opaque_reference_buffer`). Actor, family, part and batch counts therefore follow from the buffers they size, with no separate count limit. The 128 MiB constant stays only as the admission floor: a device below it is not admitted to the GPU scene at all.

The memory cost scales with the scene: about 640 bytes per reference row across the two frame slots (80 B reference, 128 B stock object, 64 B colour row, 48 B depth row, times two). By default these buffers live in host-visible cached memory. The 1,056,064-row paste costs about 645 MiB.

Covered by `Native/tests/gpu_opaque_reference.cpp`, which publishes 9,000 actors with 1,100,000 reference rows and checks every actor in the main view. It passes with Khronos validation and zero validation errors. `Native/tests/gpu_opaque_admission.cpp` checks `binding_range`.

### Safety net

A scene past what the device can bind, or past available memory, is refused with `gpu_opaque::CapacityError`. Scene calls return result `-2`, and managed code throws `GpuSceneCapacityException` (an `InvalidOperationException`). Nothing published changes. `VulkanScene.RefuseGpuScene` hands every actor back to the pass path, logs one line, and holds GPU ownership off until the scene shrinks to three quarters of the actor count it was refused at. This is a last resort, not the design. A refusal never fails a frame.

### References sized by what is visible (lifted)

The CPU used to reserve the worst case: every LOD pair of every part in every active view (`derive()` in `gpu_opaque_resident.inc`). The GPU already allocates references compactly, from a prefix scan of what is actually visible. So a large scene paid memory for rows it never wrote: about 640 bytes per reserved row, across the two frame slots.

Now:

- **Floor.** A resident publication whose worst case fits under `SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR` rows (default 1,048,576: every scene the old fixed ceiling held) keeps exact worst-case sizing. Those scenes behave as before.
- **Past the floor.** The reference tables are sized to `max(floor, 2 × peak)`, bounded by the worst case and by the binding range. The peak is the largest reference total the GPU has reported.
- **Report.** Stage 5 writes the frame's whole reference total (also past capacity) after the superblock offsets. Each frame slot copies it, with the overflow word, into a 16-byte host-cached mirror (`Slot::totals`). `prepare_opaque_reference` reads the mirror when the slot comes back, which begin_frame has already waited for.
- **Growth.** At the next scene call (`queue_gpu_scene_frame`), a frame that passed three quarters of the capacity, or overflowed it, republishes at `max(2 × peak, 1.5 × capacity)`. That is one republication, and capacity at least doubles the observed peak each time, so growth is rare. Capacity never shrinks while the scene lives.
- **Overflow.** A frame past capacity draws the references that fit, instead of nothing. Scatter skips rows past capacity, emission clamps each group to the rows that were written, and only argument-arena overflow (bit 2) still stops emission and run compaction. Groups are laid out part-major and then by view, so the main view of each part comes before its shadow views. Overflow lasts about two frames, until the mirror is read and the tables grow.
- **Validation.** The worst-case checks (`validate_opaque_reference_capacity`, "current resident views exceed reference capacity") are skipped only for a publication sized this way. Callers that size explicitly, including the direct `sevk_opaque_reference_init` test path, keep the strict contract.
- **Off switch.** `SE_VULKAN_GPU_OPAQUE_VISIBLE_SIZING=0` always reserves the worst case.
- **Diagnostics.** `sevk_gpu_scene_reference_sizing` (managed: `NativeBackend.GetGpuReferenceSizing`) reports capacity, worst case, whether the publication is visible-sized, peak and latest totals, the growth count, and the floor. Each growth also logs one line to stderr.

Covered by the `GpuOpaqueStockRaster --visible-sizing-only` lane (61 checks, zero validation errors). It needs `SE_VULKAN_GPU_OPAQUE=1`, `_DEVICE_LOCAL=1`, `_RESIDENT_DELTAS=1`, `_OWNED_INPUTS=1`, `_REFERENCE_FLOOR=1` and `VK_LAYER_PATH=Native\build\validation\Bin` set in the parent shell. The floor of one row starts the fixture undersized. Every overflowing frame still matches the native control's main image, the tables grow within four frames with exactly one republication, and the grown scene then matches native colour and shadow depth in both slots. A 64-actor crowd grows once more and then holds steady. The fixture needs 4 rows against a worst case of 1,836, and the crowd 260 against 2,636.

Still worst-case: the per-view argument arena (`draw_capacity` × views). It is laid out in fixed per-batch ranges, so sizing it by what is visible needs dynamic ranges. That is the next memory item for very large scenes.

## The pass path's world arenas (lifted)

The pass path is the fallback when the GPU scene refuses, so its own per-frame and resident arenas follow the device too. Each was a CPU vector plus a GPU upload with a fixed budget that threw (`-1`, "Exception in render!"). Each now grows on demand: the CPU vectors geometrically, the GPU slot buffers when a frame needs more (`world_buffer`).

| Limit | Where | Before | Now |
| --- | --- | --- | --- |
| World packets per frame | `NativeWorld.cs`, `NativeEmitters.cs`, `queue_world` (`world_render.inc`), `queue_world_recipes`, `append_models` | 65536 draws | no count limit; the packet list, draw tables and per-draw GPU buffers grow with the frame |
| Per-frame world object upload | `world_render.inc`, `world_recipes.inc` (queue and object arena) | 256 MiB | the arena bound (below) |
| Native pass stream | `native_pass_render.inc` | 256 MiB | the arena bound |
| Retained object records | `world_object_records.h` | 256 MiB | the arena bound; records unseen for three frames are reclaimed first at the bound, as before at 256 MiB |
| World instance arena | `world_instance_arena.h` | 256 MiB per frame | the arena bound; per-frame instance dedup unchanged |
| Model registration | `world_models.inc` | 65536 definitions, 256 MiB resident | definitions and their CPU-resident constants grow; the only bound is the handle format (32-bit index) |
| Model expansion per frame | `world_models.inc` | 65536 packets, 256 MiB objects / instances | no packet limit; objects and instances at the arena bound |
| Bulk model representations | `NativeSceneModels.cs` | 65536 | grows with the scene |
| OLD cell / voxel cell frames | `old_cells.inc`, `voxel_cells.inc` | 256 MiB uploads, `max_frame_draws` = 2^20 | no draw limit; objects and instances at the arena bound |
| World recipes | `world_recipes.inc` | 2^20 | grows; the only bound is the handle format (32-bit index) |
| Managed packet arenas | `NativeWorld.cs`, `NativeWorldBlob.cs` | 256 MiB | grow geometrically to the runtime's array bound (`MaxArenaBytes`, just under 2 GiB on .NET Framework) |

**The arena bound** is `world_capacity::arena_limit` (`capacity_error.h`): the device's `maxBufferSize` (maintenance4, core since Vulkan 1.3), and no more than 4 GiB − 256. The 4 GiB comes from formats, not from a budget: draw objects are bound at Vulkan dynamic uniform offsets, which are `uint32_t`, and the queue ABI's byte counts and `WorldDraw::object_at` / `instance_at` are 32-bit. That is sixteen times the old constant; past 256 MiB of objects a frame is already well over a million draws. Widening the instance-stream offsets to 64 bits would lift the bound for vertex-bound streams (instances, native pass streams) to `maxBufferSize` alone, but needs a queue ABI change.

**Storage-range bindings.** The voxel twins bind the frame's whole object buffer as one storage range. That binding is clamped to the device's `maxStorageBufferRange` (`world_storage_range`); resident and shadow twin draws are admitted only below `min(2^28, maxStorageBufferRange)` (2^28 is the 24-bit `firstInstance` offset / 16), and the indexed twin keeps the per-draw path for a frame whose objects pass the range. The velocity pass's whole-buffer binding of the native-cell history stream does the same. The buffers themselves grow past the range with the frame.

**Past the bound.** Nothing throws a generic failure:

- Queue calls (`sevk_queue_world*`, `sevk_world_object_arena`, `sevk_append_models`, recipe and model registration) refuse with `gpu_opaque::CapacityError` (result `-2`) before the frame is published. Managed code throws `GpuSceneCapacityException`; so do the managed arenas past their array bound. The frame launch (`MyVulkanRender`) catches it, clears the queued world (`DiscardQueuedWorld`) and draws that frame without its world, logging the first refusal and every 600th (`WorldCapacityRefusals`). The next frame queues again.
- Recording-time arenas never fail the frame. OLD cell emission keeps the draws that fit; voxel cell emission drops the record that does not fit and the rest of the frame's records; a native pass stream past the bound turns `pass_ready_now()` off for that frame. Each is counted (`Renderer::capacity_drops`, the last reason in `capacity_note`, "capacity drops" in record laps).

In practice memory runs out first: `make_buffer` stays within the heap budget, then falls back to system memory, as D3D11 does. Covered by `Native/tests/world_instance_arena.cpp` and `world_object_records.cpp`, which grow past 256 MiB, check the device bound and check the refusal type.

## Other limits scene size can reach (to lift)

These throw (`-1`, "Exception in render!") instead of degrading.

| Priority | Limit | Where | Value | Hit by |
| --- | --- | --- | --- | --- |
| 3 | Scene actors | `scene_actor_registry.h` | 1,000,000 | extreme actor counts |
| 3 | Model / prepared instances per batch | `NativeModelBatches.cs`, `NativePreparedSubmission.cs`, `world_models.inc` | 1,000,000 | extreme instancing |
| 3 | Glass packets per frame | `NativeTransparency.cs` | 8192 | very many glass blocks in view |
| 3 | Transparency batch | `transparency.inc` | 256 MiB | same |
| 3 | Actor view slices | `scene_actor_plan.h`, `VulkanNewActorViews.cs` | 12 | check before lifting: may be a view-role contract |

The priority 2 items are lifted (see the pass path's world arenas above). The same approach applies to these: grow on demand, bound by `maxBufferSize`, the binding range where the data is bound as one storage range, and memory; split into chunks where one draw or binding truly cannot hold it; and refuse what is left with `CapacityError`, handled without failing the frame.

## User render limits (2026-12-22)

Three limits default to DX11's values and can be raised by the player. Shadowed spotlights defaulted to 16 until 2026-12-23 and now default to DX11's 4: spot-shadow recording was a large part of Vulkan's slow combat frames (`Docs/Performance-2026-12-22-ExplosionStall.md`). A stored 16, which was the old default and floor, moves to 4 once on load (`ShadowedSpotRevision`); a higher stored value stays. They are set in the plugin's config dialog (Pulsar) and on the Rich HUD page **Vulkan → Graphics**, which also has **Reset to Defaults**. Each slider starts at the default, so a limit can only go up.

| Limit | Default | Maximum | Step | What sets the maximum |
| --- | --- | --- | --- | --- |
| GPU particles | 409,600 (DX11 `MyGPUEmitters.MAX_PARTICLES`) | 4,096,000 | 102,400 (stored rounded to 256) | Memory: about 100 bytes a particle (64 particle, 4 dead, 2 × 4 alive, 24 index), 410 MB at the maximum. The stock `InitDeadList` and `Reset` shaders run 256 threads a group. |
| Point lights at Extreme light quality | 4096 (DX11 `MAX_POINT_LIGHTS_EXTREME`) | 32,768 | 1024 | The light-tile shader's group-shared mask: 1024 words, 4 KiB (`LightTileShader.MaskBits`). |
| Shadowed spotlights | 4 (DX11 `MyShadows.PrepareSpotlights` renders the 4 nearest) | 24 | 1 | The GPU scene's 64-bit view masks: 15 fixed views plus 2 per shadowed spot is 63 at 24. |

How it works:

- **Settings**: `Config.ParticleLimit`, `PointLightLimit`, `ShadowedSpotLimit`, stored in `Vulkan.cfg` (`BackendConfiguration`) and clamped by `Bootstrap/RenderLimits.cs`. The slider setters only change `Config`, which schedules the usual debounced save on a timer.
- **Applying**: `RenderLimitsState.Poll` reads them once a frame on the Apply thread and takes a new value only after it has held for 400 ms, so dragging the particle slider does not reallocate the particle buffers on every step. Apply latches the values with the frame's light selection (`LightFrame.Limits`); Build sends them with `sevk_set_render_limits` just before that frame's `sevk_set_lights` (`VulkanScene.CommitLights`). The native checks and the managed budgets therefore always agree, also with split Apply/Build threads.
- **Native**: `Native/src/render_limits.h` holds the defaults and maxima. `sevk_set_render_limits` refuses anything below a default, above a maximum, or a particle count that is not a multiple of 256. `sevk_get_render_limits` reports what is applied.
- **Particles**: a new capacity retires the particle, dead, alive and index buffers (`retire_buffer`, freed after the frames that used them complete). The next frame makes them at the new size and reruns `InitDeadList`, so the particles alive at that moment disappear once. The emit check and the dead-list dispatch follow the capacity.
- **Point lights**: the total and the per-tile list are now separate. `maxTileLights` in the stock Frame stays DX11's per-quality value (at most 4096), so the tile buffer (tiles × (per-tile + 1) × 4 bytes, already 470 MB a frame slot at 5120×1440) does not grow with the total. The light-tile shader (contract `StockDepthTiles-Ordered32768-3`) marks lights in the mask and lists each tile's lights in index order, stopping at `maxTileLights`; the scene orders lights by distance, so a tile with more than 4096 keeps its nearest. The conservative list (tiles off) lists the same first lights. Lower light qualities keep DX11's 256 / 512 / 2048 as both total and per-tile.
- **Shadowed spots**: `VulkanScene.SelectFrameLights` casts up to the limit; `set_spots` refuses more. The 32-spot total and the 64 spot identities are unchanged.

Guest shaders (Anomaly packs) see the same per-tile contract: `TileIndices` lists at most `frame_.Light.maxTileLights` per tile. With a raised point-light limit, the light list (`t13`) can hold more entries than `maxTileLights`; a pack that loops over the whole list instead of a tile list must take its count from the light constants, not from `maxTileLights`.

DX11 is not changed: its limits are constants and fixed-size buffers inside Keen's renderer, and raising them would need plugin-exclusive hooks into it. These settings are Vulkan-only.

Tests: `Tests/TransparencyGpuTests` (capacity 819,200: dead list refilled, one emitter keeps 500,016 particles alive; an off-group capacity is refused; reset to 409,600), `Tests/WorldPassGpuTests` (8192 points at Extreme: GPU and conservative tiles give identical pixels, each lit pixel equals 4096 lights, no tile lists more than 4096), `Tests/PostprocessGpuTests` (17 casters refused at 16; 24 casters each render a shadow map). All with Khronos core and synchronization validation, zero errors. Not covered end to end: 24 shadowed spots through the resident GPU scene (views 61 and 62); `Tests/LightTileShaderIntegrityTests` does not build on this tree for reasons unrelated to this change (it links `ShaderStartupProgress` without `PulsarCompatibility`).

## DX11 parity (fine)

| Limit | Vulkan | DX11 |
| --- | --- | --- |
| GPU particles | 409,600 by default, raisable ([user limits](#user-render-limits-2026-12-22)) | `MyGPUEmitters.MAX_PARTICLES` = 409,600 |
| Point lights | 4096 at Extreme by default, raisable; at most 4096 a tile | `MyRender11Constants.MAX_POINT_LIGHTS_EXTREME` = 4096 (the per-quality limits are 256 / 512 / 2048) |
| Voxel material table | 128 entries (`VulkanVoxelMaterials.cs`) | stock voxel shader contract |
| Stock debug-draw lines, foliage points, particle atlas index | stock contracts named in code | stock shaders |
| Shadowed spotlights | 4 by default, raisable to 24 (`VulkanScene.cs` stops casting at the limit; `spots.inc` refuses more) | 4: `MyShadows.PrepareSpotlights` renders the 4 nearest casters (sorted by `MyLightsCameraDistanceComparer`). `MAX_SPOTLIGHTS` = 128 is declared but never read |
| GPU-scene views | 64-bit masks, at most 15 + 2 × 24 = 63 views in use | follows from the 24 shadowed spotlights above. Plan: [GPU-scene views](#plan-gpu-scene-views) |

Vulkan already casts four times as many spotlight shadows as DX11, so neither limit is reachable by scene size today.

## Decals, GPU-scene textures and GPU-scene views

All three are inside the Vulkan host. None changes what Anomaly, its packs or dependent plugins see, so there is no Anomaly gap to file and no DX11 counterpart to build.

### Decals (lifted, 2026-12-22)

Vulkan now follows `VRageRender.MyScreenDecals` in DX11 and never refuses a decal for count. The rules live in `ClientPlugin/Rendering/Scene/DecalQueue.cs`, which has no game types so `Tests/DecalQueueTests` can run them:

- Two queues, ordinary and trail, each in least-recently-drawn order. A drawn decal and a decal that starts fading move to the back, as DX11's `ReinsertNode`.
- A new decal farther than `RenderSqDistance × qualityFactor × 4` from the camera is dropped unless it has `IgnoreOffScreenDeletion` (`CanBePlaced`). Camera and quality come from the last `Draw`. A non-world decal whose parent actor is not known yet is kept; `Draw` removes it if the parent never appears.
- When a queue's count (fading and limit-ignoring decals included) is above its limit, adding a decal fades the frontmost decal that is not fading and has no `IgnoreRenderLimits`, over six seconds. One per add, as `GetMaxDecalsNumber` in `AddDecal`.
- Limits come from `MyRenderMessageSetDecalGlobals` when both arrays have three entries; otherwise 512 / 1024 / 4096 ordinary and 1024 / 2048 / 8192 trail. LOW uses index 0, NORMAL 1, HIGH and EXTREME 2. Before this change EXTREME read a fourth entry that does not exist and fell back to 1024 / 2048.
- Every decal in range is drawn. The 16384-decal frame cap (`VulkanDecals.cs`, `sevk_queue_decals`) and the 256-batch throw (`decals.inc`) are gone. Batches of 512 per role and texture set are found through a hash map instead of a linear scan.

The only fixed bound left is the 32-bit dynamic offset of each batch's 64 KiB constant window: about 33 million decals in one frame. Past it, the extra decals are not drawn that frame; nothing throws.

Removal by parent still removes a decal when any of its parents goes away. DX11 removes by the first parent only; the wider removal never leaves a decal on a dead actor.

Tests: `Tests/DecalQueueTests` (40,000 creates at each quality, trim order, limit-ignoring decals, globals, id reuse) and `Tests/TransparencyGpuTests` (200,000 decals in one frame, 391 batches, all drawn).

### GPU-scene textures (lifted, 2026-12-22)

The GPU scene's material texture table follows the device instead of a fixed 4096.

- **Capacity** (`gpu_opaque::texture_capacity`, `gpu_opaque_admission.h`): the device's `maxPerStageDescriptorSampledImages`, `maxDescriptorSetSampledImages` and `maxPerStageResources` (less the storage bindings), minus 256 sampled images left for the other sets of a stock pipeline layout. Drivers that report about 2^32 are held to 2^24 textures, which no device memory can fill (16 GiB at 1 KiB each). It is reported in `SevkGpuOpaqueCapabilities.texture_capacity`. 4096 stays the admission floor.
- **Variable descriptor count.** About 2,700 stock pipelines are built once against the stock texture layout, so that layout cannot change size. With `descriptorBindingVariableDescriptorCount` it declares the device capacity at binding 132, the set's highest binding, and each set is allocated with the slots its publication uses. The stock shaders used to declare two arrays (colour at 132, masks at 133); the adapter now aliases both views at binding 132 (`GpuOpaqueShaderAdapter` contract `GpuOpaqueIndexedStock-8`), and `SpirvMetadataReader` accepts that one alias: two runtime sampled-image arrays on one binding. A device without variable descriptor counts keeps 4096.
- **Slots per publication** (`gpu_opaque::texture_slots`): the next power of two above the texture count plus a quarter, at least 4096, at most the capacity. The reference pipeline's binding 12 is sized to it directly, since that layout and its pipelines are rebuilt with each publication anyway. Textures added in place take free slots; when none is left the scene republishes at the next size.
- **Descriptor writes.** A publication, a new set or a replaced texture rewrites the whole array. A texture added or freed in place rewrites only the changed slots, per frame slot after its fence (`note_material_slots`, `write_material_slots`). Before, every in-place change rewrote all 4096 slots of three arrays.
- **Past the capacity**, a publication is a `CapacityError` and the scene falls back to the pass path, as before.

Tests: `Native/tests/gpu_opaque_admission.cpp` (capacity and slot sizing) and `Native/tests/gpu_opaque_reference.cpp` (20,000 textures, 32,768 slots, the parts sampling the last two and rendering as at 14 slots; one past the capacity refuses with `-2`; zero validation errors).

### Plan: GPU-scene views

No change is needed for scene size: Vulkan casts 4 spotlight shadows by default, as DX11, and the shadowed-spotlight setting goes to 24, which uses 63 of the 64 views.

Lifting it only matters for more than 24 shadowed spotlights. If that is wanted:

1. **Hidden views without a mask.** The selection table already holds a 16-byte row per actor per view. Store the occlusion-hidden bit there and drop `hidden_views` (`uint2` in the actor row, `ActorKey` in `gpu_opaque_view_batches.h`, the motion shader's load at offset 308). `NativePassQueryResult.HiddenViews` becomes a per-view list.
2. **Ids and lights past 64.** Replace `views[v].id>=64`, `light>=64` and `next_view_map` (64 entries) with arrays sized to the view count, and the spot dirty masks (`uint64_t`) with bit vectors.
3. **Shadow maps from memory.** Raise the shadowed-spotlight setting's maximum (`render_limits::max_shadowed_spots`, `RenderLimits.MaxShadowedSpots`) past 24, bounded by the memory budget (two depth maps per spot, 32 MiB at 2048²), and the spot total past 32 if wanted.

This changes the actor row layout, so the shader adapter contract has to be bumped. Do it only if more than 24 shadowed spotlights is a feature someone wants (a 4-64 range was asked for on 2026-12-23 and deferred). It costs GPU time per spotlight.

### Order

1. Decals: done.
2. GPU-scene textures: done.
3. GPU-scene views: only with a decision to cast more than 24 spotlight shadows.

## Device-bound (fine)

- `maxDrawIndirectCount` for one indirect batch (`opaque batch exceeds device indirect-count limit`).
- Push-constant size (`object_motion.inc`).
- Ray-tracing primitive and instance counts, taken from the device's acceleration-structure limits.
- Allocation: `make_buffer` stays within the VMA heap budget, then falls back to system memory, as D3D11 pages to system memory.

## Contract checks (not scene size)

Input validation and layout checks, such as guest packet sizes, shader-interface ABI, `tenant` ranges, `invalid ... range` and `malformed ...` messages, the 32768 appearance entries per actor, and the 16 MiB voxel upload chunk (a chunk size, not a cap). They reject malformed input, not large scenes.
