# Variable-rate voxel shading (2026-12-20)

Suggestion 4 from the Vulkan feature review: use `VK_KHR_fragment_shading_rate` against the voxel G-buffer's pixel cost, the largest GPU-side gap to DX11. Since the in-flight terrain screenshots below passed, the plugin setting turns it **on by default**.

## What changed

- **Device.** When the driver offers pipeline and attachment shading rates, an `R8_UINT` storage/rate-attachment format and a 16x16 (or nearest supported) rate texel, the device enables them (`SE_VULKAN_SHADING_RATE_DEVICE=0` skips the extension). Every pipeline built through `world_graphics` then carries `VK_PIPELINE_CREATE_RENDERING_FRAGMENT_SHADING_RATE_ATTACHMENT_BIT_KHR`, which dynamic rendering requires for any pipeline drawn in a pass with a rate image.
- **Which pipelines.** Only pipelines built for voxel G-buffer ids (20, 21 and their fade banks: stock, draw-index and bindless twins, and pack voxel owners) get rate state: 1x1 pipeline rate, attachment combiner `REPLACE`. Every other pipeline has no rate state (1x1, `KEEP`), so it stays at full rate in the same pass.
- **Rate image** (`shading_rate.inc`, `Assets/Shaders/shading_rate_cs.hlsl`). After the opaque scene is lit, at the point where `world.hdr` becomes shader-readable for postprocess, one compute group per 16x16 tile reads the tile plus a one-pixel border. It measures the largest neighbour luminance step along each axis against the tile's mean luminance. An axis whose steps all stay below the contrast limit (`SE_VULKAN_SHADING_RATE_THRESHOLD`, default 0.05) is shaded at half rate, giving 2x2, 2x1, 1x2 or 1x1 per tile. The next frame's G-buffer pass attaches the image; resumed render-pass instances (parallel main recording) copy it.
- **Counters.** Tile counts are tallied in device memory and copied to a readback buffer. The first version did the atomics on host-visible memory, which cost about 0.2 ms a frame over the bus.
- **Switches.** In game: **Vulkan › Advanced › GPU shading › Variable-rate terrain shading**, ticked by default (applies after a restart). The plugin publishes `SE_VULKAN_SHADING_RATE=1`; an inherited `SE_VULKAN_SHADING_RATE=0` turns it off. The native renderer alone (tests, no plugin settings) still defaults to off. `sevk_set_shading_rate` / `NativeBackend.SetShadingRate` toggle it at runtime, and `sevk_get_shading_rate_stats` reports the tile mix.
- **Harness.** `Run-Isolated.ps1 -CompareShadingPixels` captures paused full/variable/full screenshots from the saved camera. `SE_VULKAN_FLIGHT_SHADING_AB=1` (with `SE_VULKAN_FLIGHT_HOLD_SECONDS=13`) captures full, limit 0.05, limit 0.10 and full again during each still flight hold, in one process; flights keep production defaults, so this switch adds its own `Draw` prefix.

## Results

Pertam-Orbit planet-1500, `-ProductRenderingDefaults -Uncapped`, 1920x1080, four interleaved runs (on/off/on/off), contrast limit 0.05:

| | Variable rate | Full rate |
|---|---|---|
| Present p50 | 2.944 / 2.958 ms | 2.978 / 2.963 ms |
| GPU frame | 1.530 / 1.536 ms | 1.564 / 1.566 ms |
| G-buffer voxel pass | 0.564 / 0.570 ms | 0.618 / 0.622 ms |
| Rate image pass | 0.025 / 0.025 ms | — |
| Main-pass fragment invocations | 1.171 M / 1.164 M | 1.274 M / 1.261 M |
| Coarse tiles | 28.7% / 28.6% (of all screen tiles) | — |

- **GPU:** the voxel pass is about 0.053 ms (about 9%) cheaper and the rate pass costs 0.025 ms, so the GPU frame is about 0.03 ms (2%) shorter.
- **Median frame:** unchanged within noise. On this machine the frame is limited by CPU recording (about 2.2 ms against a 1.55 ms GPU frame), so GPU savings don't show. They would show where the GPU is the limit: higher resolutions, weaker GPUs, or terrain-heavy views.
- **First attempt:** with the counters on host-visible memory the rate pass took 0.20 ms, and the GPU frame was 0.16 ms slower. That version was replaced before this table.

## Visuals

- **Unit test** (VoxelGpuTests): a blended three-material cell scaled across a 64x64 view, with a permissive limit (0.99), shades 15 of 16 tiles at 2x2. Changed channels differ by 1.3/255 on average; turning the feature off restores exact pixels.
- **In game:** the paused paired-screenshot lane uses the world's saved camera, which is inside a hangar with no terrain in view. Full and variable rate differ on 0.01% (limit 0.05) and 0.09% (limit 0.10) of pixels, the same order as two full-rate frames. That is evidence that non-voxel geometry is untouched, not a terrain sign-off.
- **In flight (the sign-off).** `SE_VULKAN_FLIGHT_SHADING_AB=1` on Pertam-Orbit, `rock-hold` (lit asteroid field with a base) and `planet-hold` (150 m over the planet, at night):

  | View, phase | 1x1 / 2x1 / 1x2 / 2x2 tiles | Mean abs. difference from the first full-rate shot (0-255) |
  |---|---|---|
  | Asteroid, limit 0.05 | 7756 / 157 / 77 / 170 | 0.455 |
  | Asteroid, limit 0.10 | 6958 / 223 / 134 / 845 | 0.577 |
  | Asteroid, full rate again (control) | — | 0.603 |
  | Planet, limit 0.05 | 6354 / 1334 / 97 / 375 | 0.502 |
  | Planet, limit 0.10 | 3698 / 902 / 172 / 3388 | 0.927 |
  | Planet, full rate again (control) | — | 1.142 |

  - At both limits, variable rate differs from full rate less than full rate differs from itself 9 s later. The control's differences come from sparks, a flashing light, clouds and stars.
  - On the textured asteroid rock, the mean Laplacian (a sharpness measure) is unchanged: 23.3 / 23.5 / 23.2 for full / 0.05 / 0.10 against 22.8 for the control on the main rock, and 10.82 / 10.76 / 10.76 against 10.76 on the right rock.
  - Neither view shows a 2x2 block pattern: the ratio of even to odd column steps stays at 1.01 to 1.04, as at full rate.
  - 3x crops of the rock are indistinguishable by eye.
  - The default limit stays 0.05, the one that was timed.
- **Sunlit terrain and motion.** With `SE_VULKAN_FLIGHT_SHADING_AB=1` the flight adds a `day` target: a point 30 degrees off the sub-solar point of the planet (sunlit desert with grass and shadows), seen from 150 m looking 25 degrees down.
  - **`day-hold`** (still): the same four phases as the other holds. About 19% of tiles go 2x2 at either limit (1553 / 1567 of 8160). Mean difference from full rate is 1.19 (limit 0.05) and 1.22 (0.10), against 1.31 for the full-rate control. Sharpness is 10.70 / 10.68 against 10.75 / 10.68 at full rate.
  - **`day-pan-*`** (moving at 60 m/s with 15 degrees/s of yaw): one path is replayed per arm by update tick, so every arm has the same camera at the same tick (positions match exactly in `shading-ab.json`). `day-pan-warm` loads the path's terrain first. Then full, 0.05, 0.10 and full again each take a screenshot every 30 ticks, right after the camera moves, while the rate image still comes from the previous frame.
  - **Results:** at all ten ticks, variable rate differs from full rate less than the second full-rate pass does. On the ground band (rows 300-860) the averages are 0.88 (0.05) and 0.94 (0.10) against 0.93 for the control, and sharpness matches the control to within 0.3%. Close-ups of the foreground (grass, a tree, sand ripples) can't be told apart.
- **Limits of the motion check:** each shot is one frame, so flicker between consecutive frames isn't measured directly. The check shows that the frames a moving camera produces match full rate at the 0-255 noise level of the game's own frame-to-frame variation.

## Checks

- **VoxelGpuTests:** 138 checks under the private Khronos layer with synchronization validation, zero errors (feature toggled at runtime).
- **With `SE_VULKAN_SHADING_RATE=1`, all with zero validation errors:**
  - GPU opaque reference (137,187 checks).
  - NativePassGpuTests, DepthGeometryGpuTests, ShadowOcclusionGpuTests, ProbeGpuTests.
  - GuestDepthGpuTests `--voxel-owners-only` (62 checks).
- **AdvancedRenderingTests:** 188 checks on net10.0 and net48, both arms.
- **StaticDecalGpuTests:** fails its first check ("all ten OLD cutout streams initialize beside 44 existing pipelines"). It fails the same way with the device extension skipped (`SE_VULKAN_SHADING_RATE_DEVICE=0`), so the failure predates this change.

## Limits

- **Pack voxel owners:** coarsened by pipeline id, with no opt-out. Filed on Anomaly as a `ShadingRate` manifest capability.
- **Other passes:** only the voxel G-buffer uses the rate image. Lighting, HBAO, volumetrics and clouds are fullscreen passes that would need their own opt-in. Filed on Anomaly as a shared read of the rate image.
- **No reprojection:** rates lag one frame.
- **Upscalers (2026-12-23):** paused while DLSS, FSR or a registered upscaler renders below output size. A 2x2 tile doubles the texture derivatives, so it samples one mip coarser and cancels the upscaler's `log2(render/output)` bias; the sign-off above was at native resolution only. `Tests/VoxelGpuTests/MipDetailChecks.cs` measures the sampled mip.
- **DX11:** has no shading-rate control; it stays full rate.
