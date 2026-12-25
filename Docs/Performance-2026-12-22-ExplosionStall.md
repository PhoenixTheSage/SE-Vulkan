# Explosion stall (2026-12-22)

Rocket hits on grids and asteroids stalled Vulkan for 125-190 ms, about 150-200 ms after nearly every volley. DX11
did not stall.

## Lane

`Tests/ScenePerformanceHarness` explosion lane (`SE_VULKAN_RUN_OVERRIDES='SPECTATOR_FLIGHT=1;FLIGHT_EXPLOSIONS=1'`,
`-CpuDetail -ProductRenderingDefaults -Uncapped`, Pertam-Orbit, 1920x1080 windowed). The lane holds the camera on the Industrial
Station (1310 blocks) and on the nearest asteroid. Every 1.5 s it detonates 4 stock-rocket explosions (500 damage, 4 m,
MyMissile's flags) at surfaces hit by rays from the camera. Each target has a quiet hold leg as its control. See the
harness README; summarize with `Summarize-Explosions.py`.

## Cause

Every stall was one full GPU-resident scene publication inside `queue_gpu_scene_frame` (phase `GpuResidentQueue`),
about 130 ms each: snapshot 35 ms, re-initialization 56 ms (buffers 34 ms), fills 10 ms, stock publication 7 ms.
The topology counters showed what forced them. Each explosion leg had about 820 **instance-source changes** and only
a few actor adds and removes. Rocket deformation and damage rebuild the instance buffers of the damaged grid cells,
and each rebuilt buffer registers a new source. In-place membership (`gpu_scene_place_members`) appended new sources
only for added actors. `gpu_scene_can_rebind` refused any published actor with an unknown source, so every volley
republished the whole topology.

## Fix

- `gpu_scene_append_sources` appends new sources of published actors into the spare source rows reserved at
  publication. This is the same scheme placement already uses: new rows lie beyond `source_used`, so frames in flight
  never read them.
- The topology path waits for scene idle only when a family must be rebound. Source and group changes no longer wait.
- A publication forced by running out of spare rows doubles the reserve for the next publication. The reserve stays
  within the device's source-table range, so spares never cost a publication.
- Rows of replaced sources are reused (`Native/src/gpu_source_rows.h`, test `gpu_source_rows`). Published slots count
  references per source. Dropped references settle at the end of the queue call, so a source one actor leaves while
  another takes it is never retired. A source with no references retires its rows. They wait four queued frames
  (past the queue/latch pipeline), then until the newest submission completes on the timeline, before new sources
  take them, first fit. Cube and non-cube rows never share a range: tombstone and spare slots keep the range of the
  actor they replaced, and validation reads cube rows. A publication resets everything.
  `SE_VULKAN_GPU_OPAQUE_SOURCE_REUSE=0` turns reuse off.

## Results (explosion legs; present interval in ms)

| Run | grid-boom >50 / >100 / max | rock-boom >50 / >100 / max | publications grid / rock |
|---|---|---|---|
| Vulkan before | 8 / 8 / 191 | 9 / 9 / 156 | 8 / 9 |
| Vulkan, source append | 1 / 1 / 157 | 2 / 2 / 127 | 1 / 2 (row exhaustion) |
| Vulkan, + adaptive reserve | 1 / 1 / 151 | 0 / 0 / 36 | 1 / 0 |
| Vulkan, + row reuse | 1 / 1 / 116 | 0 / 0 / 38 | 0 / 0 |
| DX11 | 0 / 0 / 27 | 0 / 0 / 15 | n/a |

With row reuse no explosion leg publishes. The adaptive, row-reuse and first DX11 runs presented at flat 60 Hz
and 120 Hz cadences in every leg, controls included, so the stall counts above stand but they carry no frame-rate
comparison (next section). The game thread's own update spikes (`gameupdate_max` 40-100 ms on both backends) are
shared game cost: the render thread does not wait for them.

## Comparable frame rates

Runs made while nobody was at the box were capped. The Vulkan frame cap defaults to the monitor maximum, and an
unattended box reports a 60 Hz display (vulkan-status: `Render waiter target: 60 FPS`; the runs at 04:59 and 05:09,
with input minutes earlier, show 240 FPS). Holding the display on (`ES_DISPLAY_REQUIRED`) does not restore it.
The harness's `-Uncapped` now also sets the Vulkan plugin's own cap preference to Uncapped. Before, it only wrote the
render waiter's target, which the plugin re-applies every frame while SmoothFrames is loaded. `-Uncapped` is required
for the explosion lane. `Summarize-Explosions.py` marks a run that was not launched `-Uncapped`, or whose control legs
sit on whole vblanks, as not comparable. `present-conditions.json` records the display hold and local input idle time.

Uncapped, row reuse, present interval in ms (mean / p99 / max; Vulkan two runs):

| Leg | Vulkan run 1 | Vulkan run 2 | DX11 |
|---|---|---|---|
| grid-hold | 3.16 / 4.72 / 55.0* | 3.12 / 4.61 / 53.6* | 3.48 / 6.25 / 11.5 |
| grid-boom | 3.30 / 6.69 / 28.1 | 3.25 / 5.66 / 26.3 | 3.47 / 4.79 / 22.1 |
| grid-after | 3.16 / 4.80 / 18.4 | 3.28 / 6.32 / 15.4 | 3.37 / 4.83 / 9.0 |
| rock-hold | 2.91 / 5.48 / 17.2 | 2.79 / 4.69 / 17.2 | 2.93 / 4.02 / 6.4 |
| rock-boom | 2.90 / 5.10 / 26.8 | 3.02 / 6.88 / 23.7 | 3.10 / 4.23 / 8.2 |
| rock-after | 2.88 / 4.51 / 15.0 | 2.82 / 4.48 / 13.7 | 3.17 / 5.69 / 8.0 |

Vulkan's mean frame is 1-11% shorter than DX11's in every leg, and neither backend stalls (no explosion-leg present
over 50 ms). Vulkan's tail is wider: the boom legs' p99 is 5-7 ms against DX11's 4-5 ms, and the worst frames are
24-28 ms against 8-22 ms. One DX11 run against two Vulkan runs, not interleaved.

\* Harness artifact. The first leg-window close (`CloseFlightWindow`, 33 ms on the update thread on its first call)
copies the renderer profiler's window under the lock the render thread takes at frame start. Leg boundaries are
fixed in time: the close starts at 18.02 s (recorded in the capped run), and the 53 ms Vulkan Draw ended at
18.05 s on only 6 M cycles (blocked, with one lock contention). Every Vulkan run, the 240 FPS baseline included,
has this one frame. DX11 has no renderer profiler, so it has none.

## First-volley stall

The 116 ms first-volley frame did not recur in three later runs: two uncapped, and one at the product cap (60 Hz on
the unattended box), where the first volley's worst present was 31 ms, one missed refresh. The harness now dissects
every Draw over 40 ms (`slow-draws.json`: render-thread cycles, JIT methods and time, GC, lock contention). None
occurred in an explosion leg. Its one sighting, in a 60 Hz run, is not attributed. Rerun the lane with `-Uncapped`
if it reappears in play; `slow-draws.json` will then say whether the thread was blocked or working.

## Beating DX11 in combat

Goal, on paired uncapped runs over both boom legs: Vulkan's mean present interval at most 0.9x DX11's, its p99 and
max no higher than DX11's, and no more frames over 7 ms than DX11.

Where Vulkan lost (before this round):

- **GC.** About 4.5 gen0 collections a second against DX11's 1, with 155-172 ms of pause per boom leg. DX11's slow
  frames were all GC frames. Allocation sampling (`FLIGHT_ALLOC=1`) found per-frame garbage in steady flight:
  - a closure in `PassGlassFor`, about 150 MB per leg. A lambda capturing the `model` parameter made C# allocate
    its closure on method entry, cache hits included;
  - the transparency draw array, depth flags, pin list and billboard copy, made fresh every frame;
  - five arrays per billboard. Three temporaries are gone; `Vertices` and `Data` remain because of the packet's shape;
  - light and spot packets, and a frustum per light group.
- **Diagnostics in the serial section.** Once a second `SampleDiagnostics` read about a dozen native stats getters
  inside the split's serial section. Each one waits out the recording in flight, costing 5-15 ms. With build stages
  they are now read on the build thread, where the launch thread is idle (after `JoinLaunch`), and the render
  thread only formats them.
- **GPU-scene membership in the build stage.** A new family appended in flight
  (`gpu_scene_append_families`) waits for the recording before it commits, which made 16-31 ms
  `GpuResidentQueue` frames. Its cost is now split into planning and the idle wait (`AppendFamiliesPlan`,
  `AppendFamiliesIdle`).
- **Harness.** The leg-end `CloseFlightWindow` sorted every phase's samples under the profiler gate. The render
  thread takes that gate for every frame, so it gave each leg one 25-39 ms frame: the boom legs' max. Tails are now
  sorted outside the gate.

The lane now attributes every present over 7 ms (it was 25 ms) and `Summarize-Explosions.py` tallies each slow frame's
largest phase.

First paired batch (Vulkan V1 and V2, DX11 between them; mean / p99 / max ms, then frames over 7 ms). V1's
and V2's max is the harness close noted above; those runs predate the close fix:

| Leg | V1 | DX11 | V2 |
|---|---|---|---|
| grid-boom | 3.33 / 6.42 / 40.8 (31) | 3.56 / 6.89 / 16.3 (30) | 3.25 / 5.92 / 27.8 (25) |
| rock-boom | 2.91 / 4.98 / 27.2 (17) | 3.10 / 5.63 / 8.8 (7) | 2.87 / 4.95 / 27.5 (10) |

Mean is now 0.91-0.94x DX11 and p99 is below DX11 in both legs. Gen0 dropped to about 2.7 a second (DX11 1.2). Every
Vulkan frame over 7 ms is Draw-bound: most wait on the recording in flight (`EndUploads`), then `QueueWorld`, then
membership work. Max and the frame count over 7 ms still miss.

Second paired batch, with the close fix and the new native build (same layout):

| Leg | V3 | DX11 | V4 |
|---|---|---|---|
| grid-boom | 3.23 / 6.07 / 20.4 (24) | 3.36 / 4.90 / 19.9 (11) | 3.37 / 7.07 / 19.9 (48) |
| rock-boom | 2.96 / 5.73 / 13.3 (18) | 3.08 / 5.54 / 8.7 (6) | 2.92 / 5.07 / 17.6 (13) |

The leg-end harness frame is gone: the close still takes 34-41 ms, but it no longer blocks Draw. Against this quieter
DX11 run, Vulkan's mean is 0.95-1.0x, its p99 is level, its grid-boom max is level, and its rock-boom max is 1.5-2x.
Vulkan has 2-4x DX11's frames over 7 ms. **The goal is not met.** What is left:

- **`BuildJoin` waits.** These are 12-19 ms frames where the build thread recorded only 2-4 ms of work. They line up
  with heavy game updates (explosion physics): half the slow frames have an update over 2 ms, against under a fifth
  of all frames. The likely cause is the build and launch threads losing their cores to the update's parallel
  workers. DX11 renders on one thread and does not wait on a second one. This needs per-frame build-thread cycles
  (wall against cycles) to confirm.
- **`EndUploads`.** Waiting for the previous frame's recording is still the largest phase in most frames over 7 ms.
- **GC.** 2.5-2.7 gen0 collections a second against DX11's 1.0, about 100 ms of pause per boom leg (it was 155-172).
- **Unexplained allocations.** The second batch's allocation run attributes about 180 MB per boom leg to 96- and
  128-byte arrays and a 176-byte `Layout`, against a few MB in the first batch. The hold legs show it too. Voxel
  state is identical between the runs, and no source changed outside this round's three files. Allocation stacks
  are needed before acting on it.
- **Membership work.** Appending families now costs 5.4 ms of planning and no measurable idle wait (one call a
  leg). `Capacity` and `OwnedBindings` cost about 1 ms a call, 10-18 calls a leg.

### Where the build-thread waits come from

The lane now dumps, for every frame over 7 ms, the build lane it waited on and the frame before it, with each
phase's wall time and thread cycles (`slow_phases` after `||`). With `SE_VULKAN_CRITICAL_PROFILE=1` and
`SE_VULKAN_CRITICAL_STRIDE=1` it also keeps every native recording over `SE_VULKAN_SLOW_RECORD_US` (default 4000),
with its critical-profile rows (`slow-draws.json`, `Recordings`). `Summarize-Explosions.py` matches both to the
slow frames.

- **Not starvation of managed work.** On the waited-on lanes, the work phases run at full clock (about 3.55
  Mcycles/ms on this box). The lost time is all waits: the render thread waits on the build (`BuildJoin`), the build
  on the launch (`LaunchJoin`), and the launch on the previous recording (`EndUploads`).
- **Priority does not help.** Raising the recording stage (`SE_VULKAN_STAGE_PRIORITY=highest`, new) and the job
  workers (`SE_VULKAN_JOB_PRIORITY=highest`) left slow frames within noise (49/50 baseline, 70/39 and 50/35 by leg).
- **The recording is long.** 44 of 48 and 108 of 109 grid-boom slow frames end a recording over 4 ms. Those
  recordings run at about 80% of full clock, so this is CPU work, not GPU or present waits. Spot-light shadow
  recording (`SpotRecord`) looked like the largest part, about 40-50%, then cascade shadow workers; that summed
  parallel worker lanes and is corrected below. The per-recording mix is
  the same in hold and boom legs; combat makes these recordings more frequent. Sampling every frame slows the run
  (mean 4.4-4.9 against 3.2 ms), so read these numbers as shares, not costs.
- **Vulkan shadows more spots than DX11.** DX11 casts the 4 nearest spot shadows (`MyShadows.PrepareSpotlights`,
  `num2 < 4`). Vulkan's default is 16 (`Docs/ResourceCaps.md`, raise-only). In this scene it averages 7.4 spot maps
  and about 1,560 spot depth draws a frame. `SE_VULKAN_SHADOWED_SPOTS=1-24` (diagnostic) overrides how many of the
  nearest spots cast, so the lane can measure DX11's budget.

Spot budget batch (interleaved; boom legs, mean / p99 / frames over 7 ms):

| Run | grid-boom | rock-boom | spot depth draws |
|---|---|---|---|
| Vulkan, 16 spots | 4.46 / 8.93 / 83 | 4.15 / 7.78 / 66 | 32.4 M |
| Vulkan, 4 spots | 3.99 / 8.46 / 71 | 3.79 / 7.37 / 52 | 16.7 M |
| DX11 | 3.97 / 6.31 / 24 | 3.53 / 5.72 / 17 | - |
| Vulkan, 16 spots | 3.99 / 8.11 / 62 | 3.72 / 6.72 / 35 | 37.2 M |
| Vulkan, 4 spots | 5.47 / 11.04 / 148 | 4.16 / 8.08 / 66 | 14.0 M |

The box was busier than in earlier batches. The last run is disturbed: its hold legs are 25-40% slower too. Halving
spot depth draws gave about 10% on mean in the clean pair, but the batch cannot separate that from noise, and
Vulkan does not beat DX11 here at either budget. Lowering the default would change Vulkan's documented shadow
quality (`Docs/ResourceCaps.md`); that is a product decision, not taken here.

### Correction, the 4-spot default, and spot recording cost (2026-12-23)

**The earlier spot share was overstated.** The slow-recording export summed the scene lane, the owner lane and
every worker lane. Spot and cascade recording run on up to four workers in parallel, so their rows were counted up
to four times. The export now keeps the owner lane only, which is the critical path. With that, at the new default
of 4 spots (grid-boom, profiling on), 18 of 35 slow frames end a slow recording. Its owner time is 120 ms in total,
mostly WorldPrepare 20 ms, LightingPostRecord 18, CascadeJoin 15 (waiting on cascade workers) and CommandAPI 13.
Spot recording is small, and about 40% of owner time falls outside the named rows.

**Default lowered to DX11's 4.** The shadowed-spotlight limit now defaults to 4 (range 4-24, config dialog and Rich
HUD Vulkan → Graphics). `SE_VULKAN_SHADOWED_SPOTS` overrides it for A/B lanes, with the same clamp.

**Spot recording cost**, from `SE_VULKAN_RECORD_TIMING` with the new split counters (per world frame; the report's
`PerFrame` divides by every presented frame, so multiply by Frames / world frames):

| Spots | maps | CPU caster draws | GPU-scene batch draws | cull Mcycles | caster Mcycles | batch Mcycles |
|---|---|---|---|---|---|---|
| 16 | 7.6 | 86 | 1,468 | 0.43 | 0.19 | 1.74 |
| 4 | 4.0 | 26 | 652 | 0.26 | 0.10 | 0.86 |

About 1,200 cycles per batch draw, spread over up to four workers: about 0.25 ms of parallel CPU at 4 spots.
Static and overlay bodies already admit only static and dynamic actors respectively. Pass-group scans (about 500
groups per body) and GPU-owner bookkeeping (off in production) are negligible. Every frame still records both bodies
for every spot, and the GPU skips unchanged ones through conditional rendering, so more cuts need a redesign:

- reuse each spot's recorded secondaries across frames while their inputs are unchanged. This first needs
  descriptor sets that live across frames (`opaque_stock_view_set` allocates per frame);
- or merge batches into fewer multi-draw calls.

Paired batch at the 4-spot default (uncapped, boom legs, mean / p99 / max ms, frames over 7 ms):

| Leg | Vulkan | DX11 | Vulkan | DX11 |
|---|---|---|---|---|
| grid-boom | 3.16 / 5.74 / 21.5 (23) | 3.39 / 4.65 / 16.7 (10) | 3.27 / 5.77 / 20.3 (27) | 3.32 / 4.44 / 19.5 (9) |
| rock-boom | 2.80 / 5.03 / 11.6 (12) | 3.01 / 4.08 / 7.9 (5) | 2.84 / 5.02 / 12.3 (12) | 3.00 / 4.28 / 8.2 (5) |

Vulkan's mean now beats DX11 (about 0.96× grid, 0.94× rock), but not the 0.9× goal. The tails still lose: p99 is
about 1.2-1.3× DX11's, and there are 2-3× as many frames over 7 ms. Those slow frames are still EndUploads and
BuildJoin waits on long native recordings. The next targets are the owner-lane rows above (WorldPrepare,
LightingPostRecord, cascade join) and the unnamed ~40% of owner time.

## Crash fixed in the same session

`VulkanScene.GpuRootCovers` read `MyActor.ID` from a destroyed root actor. A child's actor frame, carried forward
by `CopyFrom`, kept the reference after rocket damage destroyed the grid's root. `ActorFrame.GroupRootId` now
snapshots the ID while the root is alive, and the build thread reads only that.
