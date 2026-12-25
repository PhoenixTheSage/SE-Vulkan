#pragma once
#include <cstdint>

// User render limits, set with sevk_set_render_limits. The defaults match Keen's DX11 renderer
// (MyGPUEmitters.MAX_PARTICLES, MyRender11Constants.MAX_POINT_LIGHTS_EXTREME). DX11 renders the
// 4 nearest shadowed spotlights, and so does Vulkan by default since 2026-12-23 (it cast 16 before: spot-shadow
// recording was the largest part of Vulkan's slow combat frames, Docs/Performance-2026-12-22-ExplosionStall.md).
//
// The maxima are set by contracts in this repository, not by scene size:
// - particles: memory only (about 100 bytes a particle: 64 particle, 4 dead, 2 x 4 alive, 24 index).
//   The stock InitDeadList and Reset shaders run 256 threads a group, so capacity is a multiple of 256.
// - point lights: the light-tile shader's group-shared mask holds 32768 bits (LightTileShader.cs,
//   contract StockDepthTiles-Ordered32768-3). Each tile still lists at most tile_point_lights, so the
//   tile buffer (tiles x (per-tile + 1) x 4 bytes) does not grow with the total.
// - shadowed spots: the GPU scene's views are 64-bit masks; views 0..14 are the main view, 8 cascades
//   and 6 probe faces, and each shadowed spot adds two (15 + 2 x 24 = 63).
namespace render_limits {
constexpr uint32_t default_particles = 409600, max_particles = 4096000, particle_group = 256;
constexpr uint32_t default_point_lights = 4096, max_point_lights = 32768, tile_point_lights = 4096;
constexpr uint32_t default_shadowed_spots = 4, max_shadowed_spots = 24;

inline bool valid(uint32_t particles, uint32_t point_lights, uint32_t shadowed_spots) {
    return particles >= default_particles && particles <= max_particles && particles % particle_group == 0 &&
        point_lights >= default_point_lights && point_lights <= max_point_lights &&
        shadowed_spots >= default_shadowed_spots && shadowed_spots <= max_shadowed_spots;
}
} // namespace render_limits
