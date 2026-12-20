# DLSS motion-vector CPU cost (2026-12-20)

With DLSS on, the Pertam flight ran about twice as slow as without it (planet-1500 p50 5.2 ms against
2.6 ms). The frame is CPU-bound (GPU frame about 1.6 ms), so DLSS cannot save time there; it can only
add CPU work. Nearly all of the extra time was one render-thread step, the `object motion` lap:
2.45-2.66 ms a frame for about 28 motion draws.

## Cause

Counters inside the lap (record-timing reports; they stay in as `motion * us`):

| Part | Before |
|---|---|
| `prepare_indexed_motion` (GPU-scene actor history) | 2.54 ms |
| classic replay, signature, history copy, indexed record | about 0.1 ms together |

`prepare_indexed_motion` builds last frame's rows for every GPU-scene actor (about 8,050). Each frame it:

1. rebuilt an `std::unordered_map` of all actors (one heap node each, growing rehashes, then freeing
   last frame's map);
2. classified every family by walking all of its parts (about 36,000) to find its geometry class and
   distance-fade flag;
3. did the per-actor pass on the render thread.

## Fix

1. **Flat history by actor slot.** GPU-scene actors keep their index between frames, so last frame's
   actors are a vector indexed by slot, confirmed by the (owner, generation) key. Actors whose slot
   changed (republication; about 1 frame in 40 on Pertam) go through a map built only on those frames,
   with the same first-entry rule as before. 2.54 to 1.27 ms.
2. **Family classes cached.** Rebuilt only when `opaque_family_epoch` changes (GPU-scene publication,
   family append, stock batch registration, owner activation) or the family, part or batch counts
   change. 0.74 ms to under 0.05 ms.
3. **Per-actor pass on job workers, off the render thread.** The pass reads about 320 bytes per actor
   that the build thread just wrote, so it is cache-miss bound (about 44 ns per actor even split four
   ways). `start_indexed_motion` now runs just before the GBuffer begins (after the cascade workers are
   joined, so it does not hold up their workers) and submits four chunks; `prepare_indexed_motion` joins
   them at the replay, resolves moved actors and uploads. Headers are written straight into the slot's
   mapped buffer. Publication already waits for recording to end, so the actor tables stay fixed while
   the jobs run. `SE_VULKAN_MOTION_ASYNC=0` runs the pass at the replay instead.

## Results

Same flight, DLSS Quality through Anomaly (`Run-Isolated.ps1 -BenchmarkDlss`), against Anomaly without
DLSS, interleaved:

| | DLSS before | DLSS after | no DLSS |
|---|---|---|---|
| planet-1500 p50 | 5.19 / 5.19 ms | 3.01 / 2.94 ms | 2.61 / 2.68 ms |
| planet-1500 mean | 6.35 / 6.38 ms | 3.88 / 3.77 ms | 3.47 / 3.50 ms |
| Render-thread laps | 4.81 / 4.82 ms | 2.45 / 2.39 ms | 1.85 / 1.89 ms |
| `object motion` lap | 2.66 / 2.65 ms | 0.14 / 0.14 ms | 0.003 ms |

DLSS's extra CPU cost fell from about 2.6 ms to about 0.3 ms at the median (0.55 ms of render-thread
laps). What remains:

| Lap | DLSS - no DLSS | What |
|---|---|---|
| tonemap | +0.14 ms | almost all NVIDIA's `NVSDK_NGX_VULKAN_EvaluateFeature` recording |
| object motion | +0.14 ms | draw signature 39 us, join/upload 43 us, history copy 20 us, records 18 us |
| gbuffer | +0.07 ms | velocity G-buffer setup and the job start (22 us) |
| anomaly early products | +0.06 ms | Anomaly's early owned products for the upscaler |

A CPU-bound frame still pays this; DLSS only wins when the GPU is the limit (higher resolutions,
heavier GPU settings). A further cut would move the actor history to the GPU (copy last frame's actor
buffer and derive previous rows in the motion shader), which removes the per-actor CPU pass entirely.

## Checks

Under Khronos validation, zero core/synchronization errors: `GpuSceneLiveTests --motion-only` (429)
and `--staged-publication-only` (32); `GuestDepthGpuTests --gbuffer-velocity-only` (218),
`--velocity-probe-only` (54), `--gbuffer-velocity-gpu-only` (56), `--gbuffer-velocity-gpu-old-only`
(141). No test moves actors between slots; the in-game runs exercised that path (about 1 frame in 40).
