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
