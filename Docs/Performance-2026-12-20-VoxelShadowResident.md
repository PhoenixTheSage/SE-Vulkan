# Resident voxel cascades (2026-12-20)

Resident voxel cells already drew the main view from resident per-part commands (bindless twins, about nine indirect calls a frame). Shadow cascades still recorded every voxel part as its own draw on the cascade workers: about 3,250 cascade parts a frame on Pertam at 1500 m/s.

## What changed

- **Shadow twins.** The stock voxel shadow pipelines (52, 53) get the plain draw-index twin (`VoxelIndexedObjects-1`): the Object block is read from the frame's object storage buffer at `SV_InstanceID * 16`. The twin needs no bindless materials, because the depth stages read no material arrays. Native builds it with the stock cascade raster state (`indexed_cascade`, the twin of `stock_cascade`) and the plain state (`indexed`). Managed compiles the twin for each quality tier next to the G-buffer twins (`NativeBackend.VoxelShadowStatus`). A failed shadow twin leaves the G-buffer twins and the per-draw cascades in place.
- **Emission** (`emit_voxels_into`). Every caster part of a resident record takes a position in a `(cascade, shadow pipeline, geometry page)` bucket, once for each cascade in its record's mask. Its command is `{indexCount, 1, firstIndex, vertexOffset, objectOffset / 16}`. The draw records its cascades in `WorldDraw::resident_cascades`.
- **Prepare.** `prepare_voxel_resident` now runs before the cascade caster lists. It uploads the shadow stream to its own buffer and sets `voxel_shadow_frame`. Only then do the caster lists drop the resident draws' cascades. Stale tables keep every draw on the per-draw path.
- **Recording** (`record_voxel_shadow_resident`). The first chunk of each cascade, or the inline cascade, binds set 0 from any resident cascade draw at the cascade's projection offset, and set 3 from the slot's objects. It then issues one indirect draw per bucket. A bucket whose twin is missing at record time records its parts per draw. The draws are depth-only, so their order inside a cascade does not change the result.
- **Unchanged:** the shadow-reuse caster signature (`packet.reserved`), spot shadows, probes and guest depth views.
- **Switch:** `SE_VULKAN_VOXEL_SHADOW_RESIDENT=0` keeps the per-draw cascades. Native and managed read the same variable. The path also needs the bindless main-view path to be available.

## Results

Pertam-Orbit planet-1500, `-ProductRenderingDefaults -Uncapped`, four interleaved runs (on/off/on/off):

| | Resident cascades | Per-draw cascades |
|---|---|---|
| Present p50 | 2.914 / 2.917 ms | 2.938 / 2.944 ms |
| Render-thread laps | 2.138 / 2.154 ms | 2.332 / 2.311 ms |
| Cascade join wait | 32 / 32 µs | 185 / 183 µs |
| Cascade worker CPU (sum) | 84 / 85 µs | 748 / 737 µs |
| Cascade chunks | 2.2 | 5.7 |
| Voxel shadow calls / parts | 17.5 / 3,278 and 16.8 / 3,226 | — |
| Emission job run | 591 / 581 µs | 547 / 543 µs |
| GPU cascades pass | 0.094 / 0.092 ms | 0.084 / 0.085 ms |
| GPU frame | 1.566 / 1.565 ms | 1.554 / 1.565 ms |

- **Render thread and workers:** about 0.17 ms less recording-thread time and about 0.65 ms less cascade-worker CPU per frame.
- **Median frame:** only about 0.025 ms better. On this quiet box the cascades already ran on otherwise idle workers, and the recording thread waited only about 0.15 ms for them.
- **GPU:** the cascades pass costs about 0.008 ms more. This is the storage-buffer object read, as in the main view.
- **Emission job:** takes about 40 µs longer to fill the shadow commands.
- **Where it should pay more:** scenes with more voxel casters per cascade, or fewer free cores, where the worker time is not hidden.

## Checks

- **VoxelGpuTests:** 126 checks under the private Khronos layer with synchronization validation, zero errors.
  - The shadow twins install at all three quality tiers.
  - "Resident cells cast the packet path's cascade shadows" compares the resident cascade buckets with the per-draw packets pixel for pixel.
- **ShadowOcclusionGpuTests and DepthGeometryGpuTests:** pass.
- **GuestDepthGpuTests `--voxel-owners-only`:** 62 checks, zero validation errors.
- **SceneSubmissionGpuTests:** throws a NullReferenceException in model-file import (`Program.cs:107`). It does the same with `SE_VULKAN_VOXEL_SHADOW_RESIDENT=0`, so the failure predates this change.

## Limits

- **Pack owners:** a pack that owns pipeline 52 or 53 keeps one cascade draw per cell. The host twins stock modules only. This is filed on Anomaly (`Docs/Extensibility.md` item 4, `wiki/Framework-gaps.md`).
- **Spot shadows:** still draw voxel parts one at a time, after a per-light CPU sphere test.
- **DX11:** has no equivalent, because D3D11 has no multi-draw indirect.
