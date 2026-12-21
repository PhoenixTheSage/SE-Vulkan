# Exploration: mesh shading (2026-12-21)

This is an exploration of `VK_EXT_mesh_shader` for SE-Vulkan, done after #3 (descriptor batching) and #5 (wave compute). No code was written. Measurements come from the RTX 5070 Ti at 1080p (`-ProductRenderingDefaults -Uncapped`) on the planet-1500 flight, from the four GPU-timed runs of 2026-12-21 (`SE_VULKAN_GPU_PASS_TIMING`, about 6,500 sampled frames each).

## Device support

`VK_EXT_mesh_shader` is available, with task and mesh shaders, multiview, mesh-shader queries, and primitive shading rate. Limits: 256 output vertices, 256 output primitives, preferred workgroup size 32. Since #5, the device can enable subgroup size control and full subgroups. Task and mesh shaders need these, but nothing turns them on by default.

## Where GPU time goes

GPU frame: about 1.55 ms. Frames are CPU-bound on this machine: about 2.2 ms of recording.

| Pass | ms | What limits it |
|---|---|---|
| G-buffer voxels | 0.58–0.59 | Fragments. Variable-rate shading cut it from 0.62 to 0.57 ms by shading fewer pixels. |
| HBAO slices | 0.108 | Fullscreen (stock pixel shader) |
| Environment | 0.098 | Fullscreen |
| Cascades | 0.095 | Depth-only geometry. The only pass where vertex and triangle work could dominate. |
| Shadow resolve | 0.086 | Fullscreen |
| Foliage | 0.038 | Geometry (stock) |

The main-geometry pipeline counters per frame: 392k vertex invocations, 189k primitives reaching clipping, and 1.19M fragment invocations. That is fewer fragments than the 2.07M screen pixels. So the main view has little overdraw for occlusion culling to remove, and the triangle count is light for this GPU.

## What mesh shading could and could not do here

- **Main-view voxel G-buffer:** small gain at most. The cost is in the stock voxel pixel shaders (three triplanar materials), not in vertices. Meshlet frustum, cone and Hi-Z culling remove triangles, and triangles are cheap here. With overdraw below one there are few hidden fragments to remove.
- **Shadow cascades (0.095 ms):** the most plausible GPU target. Each cascade redraws resident voxel cells depth-only. Per-meshlet frustum culling per cascade, plus cone culling against the light, could plausibly remove 30–50% of the triangles, which is about 0.03–0.05 ms. We have not measured how many cascade triangles each cascade receives (step 1 below).
- **CPU:** no gain expected. Render-thread cost is recording. The resident voxel commands (main view and cascades) already cut voxel recording to about nine indirect draws in the main view and about 17 in the cascades. A mesh path would not remove the recording of grids, blocks or characters either.
- **Compatibility cost:**
  - A mesh path replaces the stock vertex stage. Its output must match the stock voxel vertex shaders exactly: LOD morphing, distant-planet spherization, the object block and velocity.
  - Cells need meshlets built on upload. That means more memory, plus new upload and residency code.
  - Pack voxel owners (Anomaly) supply their own vertex stages, so they would keep the old path unless Anomaly defines a meshlet-owner contract.
  - DX11 has no mesh shaders (D3D11; D3D12 has them), so this path would be Vulkan-only.

## Expected value

At best 0.03–0.05 ms of GPU time from the cascades. That is invisible while frames are CPU-bound, as #5 was. On GPU-bound setups (4K without DLSS, weaker GPUs) the voxel pixel cost also grows faster than the triangle cost, so the share would not improve much.

## If we build it anyway: the narrowest prototype

1. **Measure first (half a day):** pipeline statistics per cascade, giving input primitives, clipping primitives and the cascade time split. Use them to bound the gain before writing a mesh path. If cascades draw fewer than about 300k triangles in total, stop.
2. **Meshlets for resident voxel cells only:** build 64-vertex, 124-triangle meshlets with a bounding sphere and normal cone at cell validation, stored beside the resident cell's index data. Use voxel cells only, because stock voxel vertices have no skinning.
3. **Cascade depth twin:** a task shader culls meshlets per cascade (frustum and cone) and a mesh shader reproduces the stock voxel shadow vertex transform. Pipelines 52 and 53 get a mesh twin, in the same way as the draw-index twins. `SE_VULKAN_VOXEL_MESH_SHADOW=1`, off by default.
4. **Gate:** cascade depth must match the resident-cascade path exactly (a GuestDepth and Voxel test lane). Then run interleaved GPU-timed pairs on planet-1500 and the asteroid legs.

## Recommendation

Do not build a general mesh-shading path. Do step 1 only if the cascade share becomes worth chasing. Otherwise, the remaining feature-list items with a CPU-side payoff fit this machine better. CPU-side payoff is what shows in frame time here.
