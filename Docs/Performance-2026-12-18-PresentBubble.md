# Planet-hold present bubble (2026-12-18)

Planet-hold, 1920x1080, uncapped, product defaults, pinned plugin and harness.

| | Vulkan | DX11 |
|---|---|---|
| Median frame | ~1.60 ms | ~1.10 ms |
| GPU frame (timestamps) | ~1.29 ms | 1.036 ms (harness dx11-gpu.json) |
| Frame minus GPU | ~0.30 ms | ~0.07 ms |

About 0.23 ms of the gap is GPU work: most of it is voxel G-buffer pixel shading
(scissoring the voxel pass to nothing drops our GPU frame to 0.98 ms). The other
~0.23 ms is a presentation bubble that DX11 does not have.

## Where the bubble is

With `SE_VULKAN_RECORD_TIMING` the present worker reports, per frame:

- `present gpu wait us` ~1350-1420: the worker waits on the timeline for GPU frame N.
- `present call us` ~165-185: `vkQueuePresentKHR` then holds the queue.
- `tail present join us` ~120-180: recording of N+1 joins that present before submitting.
- `tail submit us` ~55-65: the submit itself.

So frame N+1's command buffer reaches the queue only after N's present call
returns. The GPU idles from the end of N until N+1's submit lands.

## What was tried (all reverted, none changed the median)

| Experiment | Result |
|---|---|
| Present on a second queue of the graphics family | 3.10 ms median; the present enqueue took 3.6 ms |
| Present overlap mode 2 (present before GPU completion) | 2.40-2.45 ms; the present call blocks until earlier queue work drains (1497 us) and every recording lap ran 2.5x slower |
| Recording thread presents N just before submitting N+1 | present call unchanged (182 us) |
| Present without a wait semaphore | unchanged |
| Immediate vs mailbox | both 1.65 ms, present call ~167 us |
| Exclusive fullscreen (`-Fullscreen`) | 1.63 ms, present call 172 us: not DWM composition |
| Cull compute submitted early on a second queue (`ASYNC_CULL`) | 1.63 vs 1.63 ms; join shrank 40 us, present call grew 18 us |
| No old-main secondaries | 1.69 ms: join shrank to 53 us but recording got longer |

The swapchain only becomes storage-capable/mutable-format when the Steam overlay
layer is loaded, which the harness does not load, so that is not the cause here.

## Remaining structural lever: DXGI-interop presentation

The present call's cost is in the driver's Vulkan WSI path. DX11 presents
through DXGI flip-model with the frame's work already queued. The one route
with a real chance to remove the bubble is to render into an exported
(`VK_KHR_external_memory_win32`) image shared with a D3D11/D3D12 flip-model
swapchain, synchronized with a shared fence (`VK_KHR_external_semaphore_win32`
timeline <-> `ID3D12Fence`/`ID3D11Fence`), and present with
`IDXGISwapChain::Present`. Cost: a new presentation backend, HDR/colour-space
plumbing, resize/fullscreen/overlay paths and Reflex integration. Not started;
it is the largest remaining planet-hold item after voxel G-buffer shading.

DX11 note: nothing to do on the DX11 side; it is the reference.

## Gap #2: planet-1500 against DX11 (same day, same pinned artifacts)

Two interleaved pairs, `SE_VULKAN_FLIGHT_LEGS=planet-1500`:

| | Vulkan | DX11 |
|---|---|---|
| p50 | 2.71 / 2.69 ms | 2.28 / 2.33 ms |
| Mean fps | 285 / 286 | 238 / 234 |
| Frames > 50 ms | 2 / 2 | 67 / 77 |
| Frames > 100 ms | 1 / 1 | 21 / 21 |
| p99 | 20.1 / 19.2 ms | 72.0 / 72.1 ms |

Vulkan wins throughput and hitches by a wide margin; only the median trails, by ~0.4 ms,
which is about the planet-hold steady-state gap. Unlike planet hold, the 1500 m/s median is
recording-bound: with `SE_VULKAN_RECORD_TIMING` alone (GPU pass timing forces old-main
voxel recording inline, so don't combine them) the recording laps total ~2.44 ms per frame
against a ~1.45 ms GPU frame, and the present call grows to ~350 us.

Largest laps (us per frame): cascades 323 (waiting on the cascade workers), foliage 283
(410 draws: a descriptor set allocated, template-copied and written per draw, ~690 ns each),
prepare sort 214 (keys change every frame, so sort reuse misses), prepare geometry 117,
prepare materials 110, gbuffer counters 102, acquire 99, transparency 93.

Next cuts, in order of expected value:

1. Foliage: stop building a descriptor set per draw. Share one set per (kind, color, normal)
   and move the per-draw object constants to a dynamic offset or push constant (needs the
   reflected stock layout's binding 2 to become dynamic), or record foliage on a worker.
2. Cascades: start the cascade workers earlier or give the recording thread other work
   while it waits.
3. Prepare sort: incremental reuse when only voxel cells change.

### Foliage shared sets (done)

Binding 2 of the stock and generation foliage layouts is now a dynamic uniform buffer, and
draws sharing (kind, color, normal) bind one set at their own object offset. About 400 draws
now build about 4 sets a frame. The foliage recording lap fell from 287 to 144 µs a frame.
Four planet-1500 pairs on one DLL, template against shared: p50 2.71/2.74/2.75/2.85 against
2.59/2.56/2.62/2.69 ms; fps 284/280/280/268 against 299/296/290/286. Pair 4 ran with
record laps on, which slows both arms. Hitch counts are unchanged. The remaining
144 µs is the per-draw bind, vertex-buffer bind, draw and three execution notes.

### Cascade chunks (done)

The cascades lap was the wait for one cascade's worker: join 301 us, slowest worker 445 us,
2.2 cascades updated a frame. Large cascades now split into up to four chunks recorded in
parallel. Join 92 us, slowest chunk 212 us, cascades lap 133 us (that timing run was
disturbed, so absolute laps are inflated). Four planet-1500 pairs, whole against split:
p50 2.63/2.62/2.61/2.61 against 2.53/2.59/2.57/2.52 ms. Worker time summed rose 603 to
857 us, so chunks contend with the old-main workers for cores.

### Bucket draw sort (done)

Sort lap split at 1500 m/s (4,150 draws): keys 78 us, reuse compare 11 us, sort 131 us,
save 14 us. Voxel buckets need no sort, so only a few hundred draws are compared: sort 49 us.
The paired runs ran on a busier machine (previous commit's DLL 3.17 ms in the same hour, against
2.55 ms that morning); bucket won three of four clean pairs and tied one. Key building (78 us,
parallel) is next on this lap.

### Fused sort keys (dropped)

Building each sort key inside the four-lane materials pass, while the draw is in cache, removed
the separate key pass (sort keys 79 -> 4 us) but grew the materials lap by the same amount
(125 -> 207 us) in back-to-back timed runs, so the work only moved. Clean pairs showed fused
2.95/3.03/3.04 against separate 3.07/3.08/3.08 ms, but the timed pair went the other way
(3.25 against 3.14), so it was not kept. About 4,150 keys cost about 19 ns each, and neither
four-lane pass beats a single thread, which suggests the caller runs most chunks before workers
wake. The next step on this lap is building the material-independent key fields where draws,
stock orders and owners are queued, off the recording thread.
