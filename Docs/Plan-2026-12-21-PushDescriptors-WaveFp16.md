# Prep: push descriptors (#3) and wave / 16-bit compute (#5)

Prep for items 3 and 5 of the Vulkan feature review, before mesh shading. Measured on the RTX 5070 Ti at 1080p, `-ProductRenderingDefaults`, on 2026-12-21. No behaviour changes yet; the only code added is a diagnostic.

## Device support

`vulkaninfo` on the RTX 5070 Ti (Vulkan 1.4.357) reports:

- **Push descriptors:** `VK_KHR_push_descriptor` (core `pushDescriptor` in 1.4), with up to 32 descriptors per push set.
- **Descriptor buffers:** `VK_EXT_descriptor_buffer`, including push descriptors inside descriptor buffers.
- **16-bit types:** `shaderFloat16`, `shaderInt16`, and 16-bit storage/uniform buffer access.
- **Subgroups:** size 32 (min = max = 32), 11 operation classes, `subgroupSizeControl` and `computeFullSubgroups`.

The renderer requests none of these today. Our own shaders compile at `cs_6_0`/`cs_6_5`/`ps_6_0`; stock game shaders compile from `*_5_0` at shader model 6.0, without `-enable-16bit-types`.

## #3 Push descriptors: where descriptor work goes now

**Critical-path profile** (saved camera, hangar, 1,154 sampled frames, `-CpuDetail -NativeCritical`):

| Phase | Calls per frame | ms per frame |
|---|---|---|
| Descriptor API (allocate, update, free) | 3,156 | 0.164 |
| Pool resets | 16 (includes command pools) | 0.049 |
| Command API (binds, draws, push constants) | 19,372 | 2.404 |
| Whole recording owner | — | 3.498 |

So descriptor management is about 0.16–0.21 ms of the roughly 3.5 ms recording, around 5%. On December 10 it was 3,262 calls and 0.195 ms; the resident voxel commands moved little of it.

**Census by call site:** a new diagnostic, `SE_VULKAN_DESCRIPTOR_SITES=<file>` (`Native/src/descriptor_sites.h`), writes per-site counts at shutdown. Per frame:

| Site | Hangar | Planet flight |
|---|---|---|
| `world_write_image` (`world_render.inc:195`): one `vkUpdateDescriptorSets` per image | 949 calls | 267 |
| `world_write_buffer` (`world_render.inc:194`): one call per buffer | 382 calls | 99 |
| `world_set` allocations from the per-frame slot pool (`world_render.inc:174`) | 116 sets | 48 |
| Stock opaque binds (`gpu_opaque_stock.inc:196`), 2 sets with dynamic offsets | 855 binds | 165 |
| Native pass binds (`native_pass_render.inc:98`) | 232 binds | 43 |
| Sprite binds (`renderer.cpp:2565`) | 153 binds | 158 |
| All updates / writes | 1,391 / 1,470 | 402 / 420 |
| All allocations | 116 | 48 |

(Frames are counted as queue submissions over the whole run, loading included, so the per-frame figures run slightly low.)

**Reading:**
- Almost all update calls write a single descriptor. On average a per-frame set gets 11–12 separate update calls, one per binding.
- Those per-frame sets are exactly what push descriptors replace: no pool, no allocation and no update call, with one `vkCmdPushDescriptorSetKHR` at bind time instead.
- The 855 stock opaque binds reuse a few sets with dynamic offsets. Push descriptors would not help there; they stay as they are.

**Build-out, in order:**
1. **Batch the single-write helpers (no new features).** `world_write_image`/`world_write_buffer` append to a per-set write list, flushed once before the set is bound. This drops about 1,300 update calls to about 116 in the hangar, and is the cheapest test of how much of the 0.16 ms is per-call overhead. Callers: `world_render.inc` (15), `display.inc` (14), `transparency.inc` (10), `environment.inc` (9), `probes.inc` (8), and others.
2. **Enable push descriptors on the device**, behind `SE_VULKAN_PUSH_DESCRIPTORS` (default off until timed). Add a `world_push` helper that takes the same write list, with `dstSet` ignored.
3. **Convert per-frame `world_set` layouts to push layouts** (`VK_DESCRIPTOR_SET_LAYOUT_CREATE_PUSH_DESCRIPTOR_BIT_KHR`), one owner at a time, starting with the heaviest: transparency glass/billboards, environment/foliage, HBAO slices, probes and postprocess stages. A layout qualifies only if it has 32 descriptors or fewer and is written fresh each frame. Cached material sets (`world_cached_set`) and bindless voxel sets stay as they are.
4. **Pack-owned layouts.** Pipelines for Anomaly guest/tenant stages are built from pack reflection (`stage_bindings.inc`, `guest.inc`, `tenant.inc`). Converting them changes no pack-visible contract (registers and bindings stay the same), but it must be checked against `GuestDepthGpuTests` and the pack suites.
5. **Measure** with paired interleaved runs on the hangar camera (`-CpuDetail -NativeCritical`) and the planet flight. Success is a lower recording-owner time, not just fewer calls.

**Expected value:** at most about 0.2 ms of render-thread time in the hangar, less on the planet. Small, but frames are CPU-bound here, so it counts. Step 1 alone may capture much of it.

**DX11:** not a parity gap. DX11 binds resources directly with no descriptor-set objects; this is a Vulkan API-overhead fix only.

## #5 Wave (subgroup) and 16-bit compute

**GPU passes, planet-1500 flight, full rate** (`gpu-2-vrs0.json`, GPU frame 1.564 ms):

| Pass | ms | Shader | Ours? |
|---|---|---|---|
| G-buffer voxels | 0.618 | stock voxel pixel shaders | no (now variable rate) |
| HBAO slices / blur / depth | 0.108 / 0.039 / 0.021 | stock pixel shaders (`ps_5_0`, 16 slice draws) | no |
| Environment | 0.098 | stock | no |
| Cascades | 0.095 | stock depth | no |
| Shadow resolve | 0.086 | stock | no |
| Prepare opaque reference | 0.062 | `gpu_opaque_reference_cs` | **yes** |
| Bloom | 0.054 | stock | no |
| Probe blend | 0.037 | stock | no |
| Shading rate | 0.025 | `shading_rate_cs` | **yes** |
| Light tile selection | 0.019 | `LightTileShader` (generated) | **yes** |

**Reading:**
- The compute shaders we own total about 0.11 ms. The large passes are stock pixel shaders.
- Wave ops and FP16 could plausibly save 20–40% of each owned pass, so about 0.02–0.05 ms of GPU time.
- Frames are CPU-bound on this machine (about 2.2 ms of recording against a 1.56 ms GPU frame), so none of it shows in frame time here. It matters only where the GPU is the limit: 1440p/4K without DLSS, or weaker GPUs.

**Build-out, in order:**
1. **Device and compiler plumbing (no behaviour change).**
   - Request `shaderFloat16`, `shaderInt16`, 16-bit storage and `subgroupSizeControl`/`computeFullSubgroups` when present.
   - Report them in `vulkan-status.txt`.
   - Add an opt-in per-shader `-enable-16bit-types` and `cs_6_6` profile in `Native/CMakeLists.txt`.
2. **`gpu_opaque_reference_cs`** (largest owned pass): replace groupshared reductions and scans with `WavePrefixSum`/`WaveActiveSum` (subgroup 32), and pack bounds/flags in 16 bits where precision allows. Bit-exact output is required; `GpuOpaqueReference` (137,187 checks) is the gate.
3. **`shading_rate_cs`:** use wave reductions for the max/sum (replacing groupshared) and `float16_t` luminance. The `VoxelGpuTests` shading-rate check is the gate.
4. **`LightTileShader`:** subgroup ballot to compact per-tile light lists. The light-tile pixel comparison lane is the gate.
5. **Stock passes (HBAO, bloom, shadow resolve) are out of scope.** Changing stock shaders would diverge from DX11's output. A faster HBAO belongs on Anomaly as a pack stage that both backends can run.
6. **Measure** at 4K (or a high render scale) with DLSS off, so the GPU is the limit; paired interleaved runs with GPU pass timing.

**Expected value:** about 0.02–0.05 ms of GPU time at 1080p, which is invisible while CPU-bound. Do it after #3, or fold it into GPU-bound tuning.

**DX11 and Anomaly:**
- Stock DX11 is shader model 5 and has no wave intrinsics; `min16float` is only a precision hint there.
- Anomaly's shared HLSL uses neither today.
- If packs want wave ops or 16-bit types on Vulkan, Anomaly needs a capability define (for example `ANOMALY_WAVE_OPS`, `ANOMALY_FP16`) so one source compiles both ways. File it on Anomaly when the first owned shader ships with them.

## Suggested order

1. #3 step 1 (batch writes): cheap, measurable, no new feature.
2. #3 steps 2–5 (push descriptors), if step 1 shows per-call overhead remains.
3. #5 step 1 (device and compiler plumbing): shares the device-feature work.
4. #5 steps 2–4, measured GPU-bound.
5. Then mesh shading.

## Results: #3 step 1, batched writes (2026-12-21)

Built as `Native/src/descriptor_batch.h`, default on, `SE_VULKAN_DESCRIPTOR_BATCH=0` for the old behaviour. Rather than changing the two helpers only, the `vkUpdateDescriptorSets` wrapper queues every plain write (no copies, no `pNext`), so the inline single writes in the owners are batched too. Flush points:
- Same thread: bind, any non-queueable update, free, pool reset or destroy, `vkEndCommandBuffer`, `vkQueueSubmit2`, and destroying image views, samplers, buffer views, buffers and images.
- Across threads: job submit and finish, stage start and finish (`sevk_jobs::handoff`), the decoupled-present and submit-FIFO hand-offs, and the return of every exported call (`descriptor_batch::FlushOnExit` inside `call`, `call_scene` and `call_unlocked`, before the API lock is released).
- A diagnostic reports (to stderr, up to four times) a pool reset, free or resource destruction while other threads still hold queued writes. It did not fire in the hangar run.

**First attempt crashed.** Without the export-return flush, all three batched runs crashed with an access violation in `UploadWorldMesh` during loading, every time. Writes queued during one exported call stayed on the render thread and were flushed by the next upload's `vkEndCommandBuffer`, after the frame slot's pool had been reset. The export-return flush fixed it.

**Timing**, hangar saved camera, `-CpuDetail -NativeCritical`, interleaved on/off/on/off, about 1,145 sampled frames each:

| Phase (ms per frame) | On 1 | Off 1 | On 2 | Off 2 |
|---|---|---|---|---|
| Recording owner | 3.396 | 3.589 | 3.414 | 3.552 |
| Descriptor API (calls) | 0.101 (482) | 0.173 (3,141) | 0.103 (482) | 0.171 (3,148) |
| Lighting/post recording | 0.635 | 0.770 | 0.632 | 0.765 |
| Command API | 2.446 | 2.433 | 2.422 | 2.417 |
| Present interval | 3.266 | 3.302 | 3.283 | 3.275 |

About 0.16 ms less recording-owner time. The present interval does not move beyond noise in this view.

**Census with batching** (per frame): 1,407 queued update calls (1,487 descriptors) go out as 118 flushes, which is about one per per-frame set. 117 set allocations remain.

**What is left for push descriptors:** the remaining descriptor API time is about 0.10 ms: 117 allocations plus 118 flushes. The largest per-frame sets (stock opaque view sets, native-pass forward sets) use dynamic uniform offsets, which push layouts cannot hold. So push descriptors could remove at most part of that 0.10 ms, and only by converting the smaller owners (HBAO, postprocess, probes, transparency, environment) one at a time.

## Results: #5, wave and 16-bit compute (2026-12-21)

Built, opt-in (`SE_VULKAN_WAVE_COMPUTE=1`), off by default because it measured no gain.

- **Device:** when compute subgroups support basic, vote, ballot and arithmetic operations with size control and full subgroups (size 4–64, dividing 64), the renderer enables `subgroupSizeControl` and `computeFullSubgroups`, plus `shaderFloat16` when present. It logs `Wave compute: on|off (subgroup min-max, fp16 on|off)` to stderr. On the 5070 Ti: subgroup 32–32, fp16 on.
- **Shaders:** `gpu_opaque_reference_cs_wave` and `shading_rate_cs_wave` compile from the same sources with `SEVK_WAVE` (the second at `cs_6_2` with `-enable-16bit-types`). The pipelines use `REQUIRE_FULL_SUBGROUPS`, and the shading-rate variant runs 64x1 groups because that flag needs the X size to be a multiple of the subgroup size.
  - The opaque prefix scan uses `WavePrefixSum` plus one groupshared pass over the subgroup totals: 2 barriers instead of 13. The result is exact.
  - The shading-rate reductions use `WaveActiveMax`/`WaveActiveSum` and store luminance as `float16_t` in workgroup memory.
  - Both check at run time that subgroup k holds group lanes [k·size, (k+1)·size). If any subgroup does not, the whole group takes the groupshared path, so results never depend on the driver's lane layout.
- **Shader admission:** `world_shader` now accepts the GroupNonUniform, Vote, Arithmetic and Ballot capabilities, and Float16, in compute shaders when the device enabled them. Without this, the wave shading-rate shader was rejected and variable-rate shading silently turned itself off.
- **LightTileShader:** left as is. It is a patched stock shader that already compacts lights with one groupshared `InterlockedOr` per light.

**Tests**, under the Khronos layer, wave on and off: the GPU opaque reference passes all 137,187 checks with zero validation errors. VoxelGpuTests passes 138 checks with zero errors, and its shading-rate check gives the same tile counts and pixel differences either way. With `SE_VULKAN_SHADING_RATE=1` set, VoxelGpuTests fails "turning variable-rate shading off restores exact voxel pixels" with wave on and off alike: its full-rate reference is then drawn with variable rate on. It is a test-setup issue, so run it without that variable.

**Timing:** planet-1500 flight, `-ProductRenderingDefaults -Uncapped`, `SE_VULKAN_GPU_PASS_TIMING`, interleaved on/off/on/off, about 6,500 sampled frames each:

| GPU pass (ms) | On 1 | Off 1 | On 2 | Off 2 |
|---|---|---|---|---|
| Prepare opaque reference | 0.0636 | 0.0623 | 0.0631 | 0.0617 |
| Shading rate | 0.0245 | 0.0247 | 0.0244 | 0.0245 |
| Light tile selection | 0.0185 | 0.0186 | 0.0184 | 0.0185 |
| GPU frame | 1.557 | 1.554 | 1.549 | 1.558 |

The opaque pass is about 0.0014 ms slower with wave on, the same in both pairs. The scan is a small part of its nine dispatches, and the variant's other code is the same. The shading-rate pass is within 0.0002 ms. So the feature stays opt-in. The device plumbing (subgroup size control, full subgroups, fp16, capability admission) is in place for task and mesh shaders, which depend on subgroups.

**Anomaly:** pack shaders get no wave or fp16 define and cannot ask for full subgroups. This is filed as Anomaly `Docs/Extensibility.md` Slice AI (2026-12-21) and `wiki/Framework-gaps.md`. DX11 (shader model 5) has no wave intrinsics.
