#pragma once
#include <algorithm>
#include <cstdint>
#include <stdexcept>
#include "se_gpu_opaque.h"
namespace gpu_opaque {
// A publication too large for the admitted storage (reference rows, argument slots, actor/family/part tables).
// Scene calls return capacity_result for it instead of -1, so the managed scene can hand the actors back to the
// pass path rather than fail the frame. Thrown before any published state changes.
struct CapacityError:std::runtime_error{using std::runtime_error::runtime_error;};
constexpr int32_t capacity_result=-2;
// storage_range below is the admission floor (the Vulkan minimum every admitted device meets), not a scene ceiling.
// Scene tables are bounded by binding_range: the device's own maxStorageBufferRange, kept below 4 GiB so the 32-bit
// byte offsets in the shaders stay exact. Actor, family, part and batch counts follow from the buffers they size; each
// buffer is checked against binding_range when it is made (opaque_reference_buffer), so no separate count limit exists.
// See Docs/ResourceCaps.md and .cursor/rules/no-hard-resource-caps.mdc.
// texture_floor: material texture slots every admitted device must hold, and the most a device without
// descriptorBindingVariableDescriptorCount gets (its stock texture layout cannot grow). texture_reserve: sampled images
// left for the other sets of a stock pipeline layout (material set 0, velocity set 2).
constexpr uint32_t texture_floor=4096, texture_reserve=256;
constexpr uint32_t required_features=255,
    storage_capacity=21, draw_capacity=65536, storage_range=128u*1024*1024,
    workgroup_size=64, max_parts=65535, max_batches=max_parts;
// NEW batches retain part identity. At 64 views their count table is <17 MiB,
// within the existing 128 MiB storage-range admission; no new GPU feature.
static_assert((uint64_t(max_batches)*64+1+64)*4<=storage_range);
inline uint64_t binding_range(uint64_t device_range){return std::min<uint64_t>(std::max<uint64_t>(device_range,storage_range),uint64_t(UINT32_MAX)&~uint64_t(255));}
// Material texture slots the device can bind: its per-stage, per-set and per-stage-resource limits, less what the other
// sets of a stock pipeline layout use. One array per layout (the stock shaders alias their colour and mask arrays at
// binding 132), so no halving. Without a variable descriptor count the stock layout is fixed at texture_floor.
inline uint32_t texture_capacity(const SevkGpuOpaqueCapabilities& c,bool variable_count){
    if(!variable_count)return texture_floor;
    uint64_t resources=c.max_stage_resources>storage_capacity+1?uint64_t(c.max_stage_resources)-storage_capacity-1:0;
    // Some drivers report about 2^32 ("unlimited"). 2^24 textures is beyond what any device memory holds (16 GiB at
    // 1 KiB each), so it never binds a real scene; it keeps the declared layout count within what drivers expect.
    uint64_t limit=std::min<uint64_t>({c.max_stage_textures,c.max_set_textures,resources,uint64_t(1)<<24});
    return uint32_t(std::max<uint64_t>(limit>texture_reserve?limit-texture_reserve:0,texture_floor));
}
// Slots a publication allocates for count textures: the next power of two above count plus a quarter (so textures
// added in place rarely force a republication), at least texture_floor, at most the device capacity.
inline uint32_t texture_slots(uint32_t count,uint32_t capacity){
    uint64_t target=std::max<uint64_t>(texture_floor,uint64_t(count)+std::max<uint64_t>(count/4,256)),slots=texture_floor;
    while(slots<target)slots*=2;return uint32_t(std::min<uint64_t>(slots,capacity));
}
// Linear work uses a two-dimensional dispatch above 65535 workgroups.
// At 64 views, group storage still fits the admitted 128 MiB range.
inline void admit(SevkGpuOpaqueCapabilities& c) {
    c.texture_capacity=texture_floor; c.storage_capacity=storage_capacity;
    c.draw_capacity=draw_capacity; c.missing_features=required_features&~c.available_features;
    c.insufficient_limits=(c.max_draw_count<draw_capacity?SEVK_OPAQUE_DRAW_LIMIT:0)
        |(c.max_storage_range<storage_range?SEVK_OPAQUE_STORAGE_RANGE:0)
        |(c.max_stage_storage<storage_capacity||c.max_set_storage<storage_capacity?SEVK_OPAQUE_STORAGE_DESCRIPTORS:0)
        |(c.max_stage_textures<texture_floor*2||c.max_set_textures<texture_floor*2||c.max_stage_resources<texture_floor*2+storage_capacity+1?SEVK_OPAQUE_TEXTURE_DESCRIPTORS:0)
        |(c.max_group_invocations<workgroup_size||c.max_group_x<workgroup_size?SEVK_OPAQUE_COMPUTE_GROUP:0);
    c.supported=!c.missing_features&&!c.insufficient_limits;
    c.enabled=c.supported&&c.requested;
}
}
