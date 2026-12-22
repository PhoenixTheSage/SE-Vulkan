#pragma once
#include <algorithm>
#include <cstdint>
#include <stdexcept>
#include <string>
namespace gpu_opaque {
// A well-formed request larger than the device (or memory) can hold: GPU-scene reference rows, a world arena past
// its device bound, and so on. Scene and world calls return capacity_result for it instead of -1, and managed code
// throws GpuSceneCapacityException, which its callers handle without failing the frame. Thrown before any
// published state changes. See Docs/ResourceCaps.md and .cursor/rules/no-hard-resource-caps.mdc.
struct CapacityError:std::runtime_error{using std::runtime_error::runtime_error;};
constexpr int32_t capacity_result=-2;
}
// Bounds of the pass path's per-frame and resident world arenas (draw objects, instance streams, native pass
// streams, retained object records, model expansion). Each grows on demand; none has a constant budget.
namespace world_capacity {
// Offsets into these arenas are 32-bit where a format forces it: Vulkan's dynamic uniform offsets
// (vkCmdBindDescriptorSets takes uint32_t) for objects, and the queue ABI's uint32 byte counts and WorldDraw's
// uint32 object_at/instance_at for both. Rounded down to 256, the largest minUniformBufferOffsetAlignment.
constexpr uint64_t offset_limit=uint64_t(UINT32_MAX)&~uint64_t(255);
// One arena: the device's maxBufferSize (maintenance4, core since Vulkan 1.3), and the 32-bit offsets above.
// A device reporting 0 (no maintenance4 limit) is bounded by the offsets alone; memory bounds both.
inline uint64_t arena_limit(uint64_t max_buffer){return std::min(max_buffer?max_buffer&~uint64_t(255):offset_limit,offset_limit);}
// Handles carry a 1-based index in their low 32 bits (recipes, model definitions).
constexpr uint64_t handle_limit=uint64_t(UINT32_MAX)-1;
inline void require(uint64_t bytes,uint64_t limit,const char* what){
    if(bytes>limit)throw gpu_opaque::CapacityError(std::string(what)+" exceeds the device buffer bound ("+std::to_string(bytes)+" > "+std::to_string(limit)+" bytes)");
}
}
