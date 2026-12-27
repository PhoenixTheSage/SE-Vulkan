# Independent guest scene-depth GPU regression

From the SE-Vulkan root, build the native library with the canonical Release script, then run:

    dotnet run --project Tests/GuestDepthGpuTests -c Release -p:RunPostBuildEvent=Never -- "T:/SteamLibrary/steamapps/common/SpaceEngineers/Bin64"

This strict hardware lane stages the freshly built native DLL and basic shaders under TestResults; it does not deploy into Pulsar or change packaged assets. It initializes the production stock world/depth shaders and exercises three independently sized D32 targets alongside eight stock cascades. A rigid caster outside the main view is selected by reserved mask bits 8–10. Checks cover analytic depth, unchanged main color, view membership, clears, non-shadow exclusion, one-frame requests and invalid target aliases.

The fixture also imports installed armor through the production VulkanScene, selects it while offscreen and main-hidden, and checks all three depth images. Setting its resident/GPU ownership flags verifies those flags do not suppress the separate collector; this is not a native residency lifecycle test. Hidden actors, empty-frame clears, current collection provenance and missing-model cancellation are checked.

The 59-check lane also covers cube/generic instance streams, a nonzero stream offset, static groups, an installed astronaut with two changing bone palettes, and a main-hidden active voxel cell created through the production mesher/cell API. Actual depth silhouettes must change with instance/bone transforms. Missing actor models cancel native views rather than certifying empty space.

Validation availability is reported; no validation-layer coverage is claimed when unavailable. Broader cutout/deformation/voxel transition variants, native residency lifecycle, loaded-world capture and the Anomaly volume transaction remain separate work.

The fixture now additionally loads the actual sibling Anomaly Release net10.0 core and runs its shared volume transaction inside a real stock world frame. Build Anomaly first with its canonical Release command. The controlled provider uses analytic emission/extinction and an injected complete empty-room snapshot; this is not a loaded game or live gas-topology capture. The 268-check lane passes analytic shared scatter/reject and actual linear-HDR composition/alpha, host reactive merge, accepted history, callback cancellation/recovery and current-product expiry. It does not certify live multi-pack/world/topology, loaded-world device-loss recovery, broader motion/material/resize or performance acceptance.

The recreation phase destroys the initial production scene/backend and creates a fresh native context. It verifies invalidation of pipelines, images and retained wrappers, one lifetime notification, cloned CPU uploads through exact GPU pixels (volume LOD, structured data, texture, celestial data and array layer), preserved producer requests, first-frame HDR fallback, resumed volume rejection with fresh history, empty occupancy, and spectator atlas/depth clears. It does not simulate a loaded world or a real driver device-loss fault.

The snapshot follow-up separates HDR and tone/upscale images, retires replaced snapshots with the existing frame-slot fences (or synchronous replay completion), and uses world render dimensions for HDR at AfterUpscale. The actual-core lane now passes 268 checks, including simultaneous distinct HDR/tone inputs and fractions 1, .5, .75, 1 through real stock tone mapping. Full volume-owner DRS/history, vendor upscale, loaded-world recovery and real multi-pack/topology remain separate gates. Native Release passes 15 tests with one optional reference skip; no validation-layer coverage is claimed.
Stage/provider follow-up: the lane now passes 268 checks. Shared volume binds remain unavailable through AfterAtmosphere fullscreen work, matching DX11 publication; the actual BeforeTonemap observer sees merged volume motion. Production FinalFrontier Fog and VolumetricClouds sources run with controlled mipmapped noise and 64x64x2 weather: every froxel passes extinction composition, both intervals commit/revoke/recover, and weather updates remove clouds while preserving fog. Texture, mip-volume and structured uploads reuse IDs rather than abandoning allocations. This does not exercise game plugin adapters, live gas topology, full volume-owner DRS/history or loaded-world performance.
The current lane passes 268 checks with validation_enabled=1 and zero Khronos validation errors. The runner automatically discovers Native/build/validation/Bin when VK_LAYER_PATH is unset and enables synchronization validation when VK_LAYER_ENABLES is also unset; caller choices remain authoritative and no global settings change. Volume-owner tests vary fractions .5/.75/1 and output 95x73, check partial grid dimensions and render-sized playerDepth/litMips, verify automatic history rejection/recovery, and restore the original output. Native guest frame dimensions now use the planned world extent before EndFrame; fresh sampled images clear and transition across all mips/layers, without claiming a produced catalog entry. Postprocess images now support transfer-source snapshot copies. All 16 canonical native tests pass with the private layer enabled. Earlier validation-disabled evidence is historical. Loaded-world/plugin-adapter/vendor-upscale, actual device-loss fault and performance coverage remain separate.

## Current classic fullscreen resource gate (22 October 2026)

Use the private parity build via ANOMALY_TEST_NATIVE_DLL pointing at
Native/build-anomaly-parity/Release/se_vulkan_native.dll. Build Anomaly and this
fixture first without deployment. --classic-nulls-only runs100 actual-core checks
through the production compiler, frame snapshot, submission and GPU readback.
It covers Texture2D/3D/2DArray, StructuredBuffer, typed Buffer and SampleLevel,
missing inputs, incompatible types, upload-mode changes, unregister and both
synchronous/pipelined recording. The independent DX11 null oracle lives in
Anomaly/Tests/TransparentBindings/CatalogNullProbe.cs. Native bit23 requires
device nullDescriptor support; ABI-1 packets do not change.

--classic-null-old-host runs against an explicitly selected older native library
with bit22 but not bit23. It checks actionable refusal before pipeline creation
and continued compatibility when the compiler optimizes away unused resources.
The combined recreation lane now includes the focused classic resource gate.
The final combined998-check gate passes with validation enabled and zero errors.
Native CTest executes16 passes plus one configured reference skip. Windows live acceptance is waived for the
active parity goal; plugin adapters/vendor algorithms/performance remain separate
automated work. No deployment or player-profile changes occur here.

Set ANOMALY_TEST_PLANET_SUN_ONLY=1 with `--native-bindings-only` to run only the planet shadow checks: Final
Frontier's pack in the native sun stage, compared with Anomaly's C# formula at 4096 places, and in the native atmosphere stage from noon to midnight.
