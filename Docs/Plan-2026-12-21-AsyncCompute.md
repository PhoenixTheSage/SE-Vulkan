# Scoping: async compute (2026-12-21)

This is item 6 of the Vulkan feature review. Async compute means running compute dispatches on a second, compute-only queue so they overlap graphics work. No renderer code was written. The only change is the harness options `-Width`/`-Height` (default 1920x1080), which make GPU-bound runs possible.

## GPU-bound baseline

Planet-1500 flight, `-ProductRenderingDefaults -Uncapped -Fullscreen -Width 5120 -Height 1440` (the display's native mode), `SE_VULKAN_GPU_PASS_TIMING`, 3,935 sampled frames. GPU frame: **3.878 ms**, against 1.558 ms at 1080p. CPU recording is about 2.2 ms, so this run is GPU-bound.

| Pass | 5120x1440 ms | 1080p ms | Kind |
|---|---|---|---|
| G-buffer voxels | 1.574 | 0.589 | stock pixel shaders |
| HBAO slices / blur / depth | 0.378 / 0.121 / 0.066 | 0.108 / 0.039 / 0.021 | stock pixel shaders (post stages 33, 36/128+, 53–55; packs can replace them) |
| Environment | 0.310 | 0.098 | stock |
| Shadow resolve | 0.226 | 0.086 | stock |
| Cascades | 0.136 | 0.095 | depth raster |
| Bloom | 0.120 | 0.054 | stock |
| World compose | 0.114 | 0.033 | ours, graphics |
| Lighting sun | 0.101 | 0.029 | stock |
| **Shading rate** | **0.070** | 0.025 | **compute (ours)** |
| **Prepare opaque reference** | **0.067** | 0.062 | **compute (ours)** |
| **Light tile selection** | **0.058** | 0.019 | **compute (patched stock)** |

Main-geometry counters: 491k vertex invocations, 254k primitives and 4.22M fragments per frame.

## What could move to a compute queue

Only compute dispatches can run on a compute-only queue. The three compute passes total about **0.19 ms (5%)** of the GPU-bound frame. If each one were hidden completely behind graphics work, that is the most async compute could save. At 1080p the CPU is the limit, so the saving would not show in frame time.

The large passes (HBAO, environment, shadow resolve, bloom) are stock pixel-shader stages that packs can replace. Moving them would need compute ports. Those would belong in Anomaly so that DX11 and Vulkan match, as with HBAO in the wave/FP16 plan.

## What each move needs

- **Prepare opaque reference** runs first in the frame and fills the draw arguments that cascades and the G-buffer read.
  - It could overlap the previous frame's post-processing tail (about 0.4 ms at 5120x1440) if it went out as its own compute submission before the frame.
  - It keeps GPU-owned state across frames (selectors, spot signatures) and writes about 20 per-slot buffers that the graphics queue reads. These would need concurrent sharing (or queue ownership transfers), and the graphics submit would have to wait on a compute timeline value.
  - It also waits on the upload timeline, as the frame does.
- **Light tile selection** needs this frame's depth and feeds lighting. It could overlap HBAO (0.57 ms) only if the frame's single command buffer is split into a segment that ends after the G-buffer and signals a semaphore, and a segment that waits for the tiles before lighting.
- **Shading rate** reads the lit HDR scene and feeds the next frame's G-buffer. It could overlap post-processing with the same kind of split.
  - It cannot simply run after the frame. The HDR image's layout at frame end depends on the display path (DLSS, upscale, guest packets).
  - Its rate image and the HDR image would need concurrent sharing.

All three depend on one piece of infrastructure: splitting the frame submission into segments with timeline-semaphore edges. That has to work through every submit path (direct, the async submit FIFO, decoupled present, and Reflex submission attribution) and keep GPU pass timing correct across queues.

## Expected value and recommendation

At most 0.19 ms in GPU-bound frames (5% at 5120x1440), none at 1080p, for a change to the submit path and to the sharing of about 25 resources. A geometry-heavy test world (still to build) may shift these shares and should be measured before committing to the split. If we go ahead, the order would be:

1. A frame-split mechanism with no queue change. Measure that the split itself costs nothing.
2. Light tile selection overlapping HBAO, the cleanest edge.
3. Shading rate overlapping post-processing.
4. Prepare opaque reference ahead of the frame.

Each step would be opt-in, gated by sync validation and an interleaved pair at 5120x1440.
