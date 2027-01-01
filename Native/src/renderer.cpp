#include <unordered_set>
#include <deque>
#include "se_vulkan.h"
#include "presentation_capture.h"
#include "ray_policy.h"
#include "ray_transform.h"
#include "gpu_opaque_admission.h"
#include "render_limits.h"
#include "world_instance_arena.h"
#include "world_indirect_plan.h"
#include "world_object_records.h"
#include "world_texture_validation_cache.h"
#include "spot_bounds.h"
#include "job_system.h"
#include "native_pass_scene.h"
#include "old_cells.h"
#include "gpu_opaque_registry.h"
#include "gpu_source_rows.h"
#include "gpu_appearance_arena.h"
#include "gpu_scene_costs.h"
#include "gpu_opaque_view_batches.h"
#include "stock_main_order.h"
#include <volk.h>
#include "reflex_vulkan.h"
#include "reflex_attribution.h"
#if defined(_WIN32)
#include <windows.h>
#include <dbghelp.h>
#include <dxgi1_6.h>
#pragma comment(lib,"dbghelp.lib")
#endif
#define VMA_IMPLEMENTATION
#include <vk_mem_alloc.h>
#include <spirv_reflect.h>
#include "stage_interface.h"
#include <algorithm>
#include <array>
#include <bit>
#include <cstring>
#include <cstdlib>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <string>
#include <chrono>
#include <map>
#include <sstream>
#include <unordered_map>
// Environment switch: unset keeps fallback; "0" is off, anything else on.
static bool env_flag(const char* name,bool fallback){const char* v=std::getenv(name);return v?std::strcmp(v,"0")!=0:fallback;}
#include <mutex>
#include <string>
#include <vector>
// SE_VULKAN_BARRIER_CENSUS=1 (diagnostic): counts pipeline barrier calls, and those that wait on or block all commands,
// per frame mark of the recording thread; secondaries recorded on workers count under "(worker)". Written to the GPU pass report.
namespace barrier_census {
    inline const bool enabled=env_flag("SE_VULKAN_BARRIER_CENSUS",false);
    inline thread_local const char* mark="(worker)";
    struct Row {std::string name;uint64_t calls{},full{};};
    inline std::mutex lock;inline std::vector<Row> rows;inline uint64_t frames{};
    inline void record(VkCommandBuffer cmd,const VkDependencyInfo* d){
        if(enabled){bool full=false;auto all=[](VkPipelineStageFlags2 s){return (s&(VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT|VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT))!=0;};
            for(uint32_t i=0;i<d->memoryBarrierCount;++i)full|=all(d->pMemoryBarriers[i].srcStageMask)||all(d->pMemoryBarriers[i].dstStageMask);
            for(uint32_t i=0;i<d->bufferMemoryBarrierCount;++i)full|=all(d->pBufferMemoryBarriers[i].srcStageMask)||all(d->pBufferMemoryBarriers[i].dstStageMask);
            for(uint32_t i=0;i<d->imageMemoryBarrierCount;++i)full|=all(d->pImageMemoryBarriers[i].srcStageMask)||all(d->pImageMemoryBarriers[i].dstStageMask);
            std::lock_guard guard(lock);Row* row=nullptr;for(auto& r:rows)if(r.name==mark){row=&r;break;}if(!row){rows.push_back({mark});row=&rows.back();}++row->calls;row->full+=full;}
        ::vkCmdPipelineBarrier2(cmd,d);}
}
#include <vector>
#include <future>
#include <functional>
#include <condition_variable>
#include <thread>
#include <memory>
#include <optional>
#include <source_location>
#include "critical_profile.h"
#if defined(_WIN32)
#include <windows.h>
#else
#include <dlfcn.h>
#endif
// Default thread placement under the frame split (Plan 3, batches 119 and 121: about 0.1 ms off the present cadence).
// With no SE_VULKAN_*_CPU variable set, the frame's pacing threads take distinct physical cores as their ideal
// processor (a hint, not a pin), skipping core 0: slot 1 the build thread, 2 the launch thread, 3 the recording stage,
// 4 the present worker. Only with SE_VULKAN_FRAME_SPLIT=1 and six or more physical cores; SE_VULKAN_THREAD_PLACEMENT=0
// turns it off. ClientPlugin's ThreadPlacement.DefaultCpu applies the same rule to the managed build and launch threads.
int default_thread_cpu(int slot){
#if defined(_WIN32)
    static const std::vector<int> cores=[]{
        std::vector<int> first;
        const char* split=std::getenv("SE_VULKAN_FRAME_SPLIT");const char* off=std::getenv("SE_VULKAN_THREAD_PLACEMENT");
        if(!split||std::strcmp(split,"1")!=0||(off&&std::strcmp(off,"0")==0))return first;
        DWORD length=0;GetLogicalProcessorInformationEx(RelationProcessorCore,nullptr,&length);
        std::vector<char> buffer(length);
        if(!length||!GetLogicalProcessorInformationEx(RelationProcessorCore,reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buffer.data()),&length))return first;
        for(DWORD offset=0;offset<length;){
            auto* info=reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buffer.data()+offset);if(!info->Size)break;
            const GROUP_AFFINITY& group=info->Processor.GroupMask[0];
            if(group.Group==0&&group.Mask)first.push_back(std::countr_zero(uint64_t(group.Mask)));
            offset+=info->Size;}
        std::sort(first.begin(),first.end());if(first.size()<6)first.clear();
        return first;}();
    return slot>0&&size_t(slot)<cores.size()?cores[size_t(slot)]:-1;
#else
    (void)slot;return -1;
#endif
}
#include "descriptor_sites.h"
// Diagnostic wrappers preserve the exact Vulkan calls and return values.
// Only sampled frames bind a thread-local collector; recording workers own
// separate lanes and are joined before the owner reduces their counters.
#define vkCmdBindPipeline(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdBindPipeline(__VA_ARGS__);})
#define vkCmdBindDescriptorSets(c,bp,l,first,n,...) (descriptor_batch::flush(),critical_profile::api(critical_profile::CommandApi,[&]{SEVK_DESCRIPTOR_SITE("bind",n);return ::vkCmdBindDescriptorSets(c,bp,l,first,n,__VA_ARGS__);}))
#define vkCmdBindVertexBuffers(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdBindVertexBuffers(__VA_ARGS__);})
#define vkCmdBindIndexBuffer(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdBindIndexBuffer(__VA_ARGS__);})
#define vkCmdDrawIndexed(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdDrawIndexed(__VA_ARGS__);})
#define vkCmdDrawIndexedIndirect(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdDrawIndexedIndirect(__VA_ARGS__);})
#define vkCmdDrawIndexedIndirectCount(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdDrawIndexedIndirectCount(__VA_ARGS__);})
#define vkCmdDraw(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdDraw(__VA_ARGS__);})
#define vkCmdDispatch(...) critical_profile::api(critical_profile::CommandApi,[&]{return ::vkCmdDispatch(__VA_ARGS__);})
#define vkCmdPipelineBarrier2(...) critical_profile::api(critical_profile::BarrierApi,[&]{return barrier_census::record(__VA_ARGS__);})
#define vkUpdateDescriptorSets(d,n,...) [&]{SEVK_DESCRIPTOR_SITE(descriptor_batch::enabled()?"queue":"update",n);descriptor_batch::update(d,n,__VA_ARGS__);}()
#define vkAllocateDescriptorSets(d,info,...) critical_profile::api(critical_profile::DescriptorApi,[&]{SEVK_DESCRIPTOR_SITE("allocate",(info)->descriptorSetCount);return ::vkAllocateDescriptorSets(d,info,__VA_ARGS__);})
#define vkFreeDescriptorSets(...) (descriptor_batch::flush(),descriptor_batch::release_point("free sets"),critical_profile::api(critical_profile::DescriptorApi,[&]{return ::vkFreeDescriptorSets(__VA_ARGS__);}))
#define vkResetDescriptorPool(...) (descriptor_batch::flush(),descriptor_batch::release_point("reset pool"),critical_profile::api(critical_profile::PoolApi,[&]{SEVK_DESCRIPTOR_SITE("reset",1);return ::vkResetDescriptorPool(__VA_ARGS__);}))
#define vkResetCommandPool(...) critical_profile::api(critical_profile::PoolApi,[&]{return ::vkResetCommandPool(__VA_ARGS__);})
#define vkResetCommandBuffer(...) critical_profile::api(critical_profile::PoolApi,[&]{return ::vkResetCommandBuffer(__VA_ARGS__);})
#define vkQueueSubmit2(...) (descriptor_batch::flush(),critical_profile::api(critical_profile::SubmitApi,[&]{SEVK_DESCRIPTOR_SITE("submit",1);return ::vkQueueSubmit2(__VA_ARGS__);}))
#define vkWaitSemaphores(...) critical_profile::api(critical_profile::WaitApi,[&]{return ::vkWaitSemaphores(__VA_ARGS__);})
#define vkAcquireNextImageKHR(...) critical_profile::api(critical_profile::AcquireApi,[&]{return ::vkAcquireNextImageKHR(__VA_ARGS__);})
#define vmaFlushAllocation(...) critical_profile::api(critical_profile::FlushApi,[&]{return ::vmaFlushAllocation(__VA_ARGS__);})
// Batched single descriptor writes must reach the driver before a set is consumed or freed (descriptor_batch.h).
#define vkEndCommandBuffer(...) (descriptor_batch::flush(),::vkEndCommandBuffer(__VA_ARGS__))
#define vkDestroyDescriptorPool(...) (descriptor_batch::flush(),descriptor_batch::release_point("destroy pool"),::vkDestroyDescriptorPool(__VA_ARGS__))
#define vkDestroyImageView(...) (descriptor_batch::flush(),descriptor_batch::release_point("vkDestroyImageView"),::vkDestroyImageView(__VA_ARGS__))
#define vkDestroySampler(...) (descriptor_batch::flush(),descriptor_batch::release_point("vkDestroySampler"),::vkDestroySampler(__VA_ARGS__))
#define vkDestroyBufferView(...) (descriptor_batch::flush(),descriptor_batch::release_point("vkDestroyBufferView"),::vkDestroyBufferView(__VA_ARGS__))
#define vmaDestroyBuffer(...) (descriptor_batch::flush(),descriptor_batch::release_point("vmaDestroyBuffer"),::vmaDestroyBuffer(__VA_ARGS__))
#define vmaDestroyImage(...) (descriptor_batch::flush(),descriptor_batch::release_point("vmaDestroyImage"),::vmaDestroyImage(__VA_ARGS__))
#include "descriptor_batch.h"

namespace {
constexpr VkFormat stock_probe_format=VK_FORMAT_B10G11R11_UFLOAT_PACK32;
thread_local std::string global_error;
void check(VkResult result, const char* operation) {
    if (result != VK_SUCCESS) throw std::runtime_error(std::string(operation) + " failed (VkResult " + std::to_string(result) + ")");
}
template<size_t N> void copy_text(char (&to)[N], const std::string& text) {
    std::memset(to, 0, N); std::memcpy(to, text.data(), std::min(N - 1, text.size()));
}
constexpr uint32_t minimum_api = VK_API_VERSION_1_4;
constexpr uint32_t required_features = 1 | 2 | 4 | 8 | 16 | 32 | 1024 | 2048 | 4096 | 8192 | 16384; // depth clamp for stock billboard rasterization; dynamic rendering, sync2, timeline, scalar, BC, shader demote, geometry, extended storage formats
bool features_supported(VkPhysicalDevice device, uint32_t& flags) {
    VkPhysicalDeviceVulkan14Features f14{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_FEATURES };
    VkPhysicalDeviceVulkan13Features f13{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES, &f14 };
    VkPhysicalDeviceVulkan12Features f12{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES, &f13 };
    VkPhysicalDeviceFeatures2 f{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &f12 };
    vkGetPhysicalDeviceFeatures2(device, &f);
    flags = (f13.dynamicRendering ? 1 : 0) | (f13.synchronization2 ? 2 : 0) |
        (f12.timelineSemaphore ? 4 : 0) | (f12.scalarBlockLayout ? 8 : 0) | (f.features.textureCompressionBC ? 16 : 0) | (f13.shaderDemoteToHelperInvocation?32:0) | (f.features.geometryShader?1024:0) | (f.features.shaderStorageImageExtendedFormats?2048:0) | (f.features.independentBlend?4096:0) | (f.features.robustBufferAccess?8192:0) | (f.features.depthClamp?16384:0);
    VkPhysicalDeviceVulkan14Properties p14{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_4_PROPERTIES };
    VkPhysicalDeviceProperties2 properties{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, &p14 };
    vkGetPhysicalDeviceProperties2(device, &properties);
    flags |= (f14.hostImageCopy ? 64 : 0) | (f14.dynamicRenderingLocalRead ? 128 : 0) |
        (p14.dynamicRenderingLocalReadDepthStencilAttachments ? 256 : 0) |
        (p14.dynamicRenderingLocalReadMultisampledAttachments ? 512 : 0);
    return (flags & required_features) == required_features;
}
bool layer_available(const char* name) {
    uint32_t count = 0; check(vkEnumerateInstanceLayerProperties(&count, nullptr), "enumerate layers");
    std::vector<VkLayerProperties> layers(count); check(vkEnumerateInstanceLayerProperties(&count, layers.data()), "enumerate layers");
    return std::any_of(layers.begin(), layers.end(), [name](const auto& l) { return std::strcmp(l.layerName, name) == 0; });
}
void load_loader(void* address = nullptr) {
    if (address) volkInitializeCustom(reinterpret_cast<PFN_vkGetInstanceProcAddr>(address));
    else check(volkInitialize(), "load Vulkan loader");
    uint32_t version = VK_API_VERSION_1_0;
    if (vkEnumerateInstanceVersion) check(vkEnumerateInstanceVersion(&version), "query loader API");
    if (version < minimum_api) throw std::runtime_error("Vulkan 1.4 loader required; update the graphics driver");
}
VkInstance create_instance(const std::vector<const char*>& extensions, bool validation, void* callback_data,
    PFN_vkDebugUtilsMessengerCallbackEXT callback) {
    VkApplicationInfo application{ VK_STRUCTURE_TYPE_APPLICATION_INFO };
    application.pApplicationName = "SE-Vulkan"; application.applicationVersion = VK_MAKE_VERSION(0, 1, 0);
    application.pEngineName = "SE-Vulkan native"; application.engineVersion = SEVK_ABI_VERSION; application.apiVersion = minimum_api;
    const char* layer = "VK_LAYER_KHRONOS_validation";
    VkDebugUtilsMessengerCreateInfoEXT debug{ VK_STRUCTURE_TYPE_DEBUG_UTILS_MESSENGER_CREATE_INFO_EXT };
    debug.messageSeverity = VK_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT;
    debug.messageType = VK_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_TYPE_PERFORMANCE_BIT_EXT;
    debug.pfnUserCallback = callback; debug.pUserData = callback_data;
    VkInstanceCreateInfo info{ VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
    info.pApplicationInfo = &application; info.enabledExtensionCount = static_cast<uint32_t>(extensions.size()); info.ppEnabledExtensionNames = extensions.data();
    if (validation) { info.enabledLayerCount = 1; info.ppEnabledLayerNames = &layer; info.pNext = &debug; }
    VkInstance instance{}; check(vkCreateInstance(&info, nullptr, &instance), "create Vulkan 1.4 instance");
    volkLoadInstance(instance); return instance;
}
struct Buffer { VkBuffer handle{}; VmaAllocation memory{}; void* mapped{}; VkDeviceSize bytes{}; VkBufferUsageFlags usage{}; };
thread_local const Buffer* active_buffer_destroy{};
thread_local std::source_location active_buffer_destroy_source;
// alias: a non-owning single-layer view of another image (the cascades on the CSM array); only its view is destroyed.
struct Image { VkImage handle{}; VmaAllocation memory{}; VkImageView view{}; uint32_t layer{}; bool alias{}; };
struct Texture { Image image{}; VkDescriptorSet descriptor{}, sprite_descriptor{}; VkImageView attachment{}; std::array<VkImageView,2> detail_views{}; uint32_t stream_width{},stream_height{},stream_format{}; uint32_t offscreen_width{},offscreen_height{},offscreen_levels{};
    // Set by upload_texture: the image's format, extent and mips, and for a 4x4 one-mip BC7 texture its one block
    // (voxel arrays copy compressed layers and repeat missing-channel patterns, as DX11's file array textures do).
    VkFormat source_format{};uint32_t source_width{},source_height{},source_mips{};bool has_block{};std::array<uint8_t,16> block{}; };
struct Mesh { Buffer vertices{}, indices{}; uint32_t index_count{}, vertex_stride{};
    VkDeviceSize vertex_offset{},index_offset{};uint32_t vertex_page{},index_page{};
    VmaVirtualAllocation vertex_allocation{},index_allocation{};
    std::shared_ptr<Mesh> geometry_owner;
    uint64_t ray_stamp{};
};
struct GeometryPage {Buffer buffer{};VmaVirtualBlock block{};uint32_t unit{};};
struct MaterialKey { std::array<uint64_t,4> ids{}; bool operator==(const MaterialKey&) const = default; };
struct MaterialHash { size_t operator()(const MaterialKey& key) const noexcept { size_t h=0; for(uint64_t id:key.ids) h^=std::hash<uint64_t>{}(id)+0x9e3779b9+(h<<6)+(h>>2);return h; } };
struct Slot { Buffer lines{};
    VkCommandPool pool{}; VkCommandBuffer command{}, head{}; bool split{}; VkSemaphore acquired{}; // head: first half of a frame split for frame generation
    Buffer uniform{}; VkDescriptorSet descriptor{}; uint64_t completion{};
    std::vector<VkDescriptorSet> draw_descriptors;
    std::unordered_map<MaterialKey,VkDescriptorSet,MaterialHash> materials;
};
struct Retired { uint64_t completion{}; Texture texture{}; Mesh mesh{}; };
struct UploadSlot { VkCommandPool pool{}; VkCommandBuffer command{}; uint64_t completion{}; std::vector<Buffer> pending, reusable; uint64_t cached_bytes{}; sevk_reflex::Output reflex_output{}; };
struct SpritePush { float rect[4], uv[4], color[4], screen[2], angle; uint32_t flags; float origin[2], pad[2]; float hdr_ui[4]; };
struct MeshPush { float world[16], tint[4], hsv[4], dither, emissivity; uint32_t flags, pad; };
struct NativeFrame { SevkFrameInfo frame; uint32_t light_count, reserved[3]; SevkLight lights[64]; float shadow_matrices[4][16], shadow_splits[4]; uint32_t shadow_count, shadow_reserved[3]; };
struct StockGBuffer {
    VkDescriptorSetLayout layout{}; VkPipelineLayout pipeline_layout{}; VkPipeline pipeline{}; VkDescriptorPool pool{};
    std::array<Image,4> images{}; Image dither{}; std::unordered_map<uint64_t,Mesh> meshes;
    Buffer frame{}, projection{}, objects{}; VkDeviceSize object_stride{}; uint32_t object_capacity{};
    SevkGBufferStats stats{}; bool initialized{};
};
struct WorldPipeline { VkPipeline handle{}; uint32_t object_bytes{},type{}; bool indirect_safe{};VkPipeline stock_cascade{},stock_spot{}; uint32_t row0=0xFFFFFFFFu,row1=0xFFFFFFFFu,row2=0xFFFFFFFFu,bones=0xFFFFFFFFu; bool velocity{};
    // Voxel G-buffer only: the same shaders with early fragment tests, for draws whose dither never reaches clip().
    VkPipeline early{};
    // Voxel G-buffer draw-index twins (SE_VULKAN_VOXEL_INDEXED): read the Object block from the frame's object storage
    // buffer at firstInstance*16 (world.voxel_indexed_layout set 3), so a run of cells shares one indirect draw.
    VkPipeline indexed{},indexed_early{};
    // Voxel shadow (52, 53) draw-index twin built with the stock cascade raster state (stock_cascade's twin); the
    // plain twin is indexed. Resident cascades draw through them (record_voxel_shadow_resident).
    VkPipeline indexed_cascade{}; };
struct PassGpuState {
    native_pass::Scene scene;bool ready{};
    struct Pipeline{VkPipeline back{},no_cull{};bool velocity{};};std::array<Pipeline,28> pipelines{};
    std::array<Buffer,2> instances{},objects{},history_instances{};std::array<uint8_t,128> placeholder{};
    std::unordered_map<uint64_t,std::array<float,12>> history_rows;std::vector<uint32_t> history_offsets;uint64_t history_frame=UINT64_MAX;
    std::vector<uint32_t> offsets;std::vector<VkDescriptorSet> materials;std::array<uint32_t,64> spot_views{};uint64_t static_dirty{};
    // Per-slot material reuse (SE_VULKAN_PASS_MATERIAL_REUSE=1): the last frame's group keys and their cached sets,
    // valid while the slot's material cache, its epoch and the world mesh set are unchanged.
    struct Reuse{std::vector<native_pass::GroupKey> keys;std::vector<native_pass::Kind> kinds;std::vector<VkDescriptorSet> materials;uint64_t material_revision{},material_epoch{},mesh_revision{};bool valid{};};
    std::array<Reuse,2> reuse{};
};
struct AtlasTransient { uint64_t completion{};std::vector<VkDescriptorSet> sets;std::vector<VkImageView> views; };
struct OpaqueReferenceState {
    struct Depth {Image image;uint32_t width{},height{};bool valid{};double camera[3]{};float projection[16]{};};
    std::vector<Depth> depths;
    struct Slot {Buffer actors,views,selections,groups,references,args,draws,counts,stock_objects,stock_colour,stock_depth,stock_draws,scan,object_inputs,parts,runs,totals;bool totals_pending{};VkDescriptorSet set{};std::vector<uint64_t> versions,appearance_versions;std::vector<std::pair<uint32_t,uint32_t>> pending_parts;uint64_t run_plan_revision{};};
    std::array<Slot,2> slots;VkQueryPool compute_timing{};bool compute_timing_valid[2]{};
    Buffer families,parts,sources,vertices,indices,selectors,spot_signatures,role_parts;
    VkDescriptorSetLayout descriptor_layout{};VkPipelineLayout layout{};VkDescriptorPool pool{};
    VkPipeline compute{},graphics{},depth_pipeline{};std::array<VkShaderModule,4> modules{};
    struct Range {uint32_t first,capacity;};std::vector<Range> ranges;
    std::vector<SevkOpaqueActor> actors;std::vector<SevkOpaqueFamily> family_inputs;std::vector<SevkOpaquePart> part_inputs,gpu_part_inputs;bool needs_distance_fade{};
    uint64_t reference_colour_bound{},reference_depth_bound{},reference_forward_bound{};std::vector<uint8_t> source_inputs;
    // Visible-based sizing (Docs/ResourceCaps.md): reference_capacity follows what the GPU emitted, up to
    // reference_worst (every part in every view). The worst-case validation is skipped for such a publication.
    bool observed_references{};uint64_t reference_worst{};
    gpu_opaque::AppearanceArena object_inputs;
    // material_ids: one id per allocated texture slot (gpu_opaque::texture_slots); 0 is the fallback texture.
    // materials_dirty: rewrite every slot of that frame slot's set; material_updates: rewrite only these slots.
    std::vector<uint64_t> material_ids;std::array<bool,2> materials_dirty{};std::array<std::vector<uint32_t>,2> material_updates;
    std::vector<uint64_t> versions;std::vector<SevkOpaqueView> views;
    SevkOpaqueFrame frame{};uint32_t part_count{},view_count{},view_capacity{},reference_capacity{},draw_capacity{},source_count{},last_slot{};
    uint64_t revision{};uint32_t batch_count=1;bool initialized{},frame_ready{},published{},run_region{};
    // Room a publication leaves for families appended in place (gpu_scene_append_families); equal to the counts when
    // it leaves none. role_used is the role-list words in use (headers for family_capacity families, then the lists).
    uint32_t family_capacity{},part_capacity{},batch_capacity{},role_capacity{},role_used{};
    // The texture-removal count at which every material id was last found resident; UINT64_MAX after material_ids changes.
    uint64_t materials_checked{UINT64_MAX};
    bool view_batches{},role_streams{},stock_geometry{};std::vector<std::vector<uint32_t>> recording_batches;
    // Latched recording membership (gpu_opaque_stock.inc): the job's persistent output and whether apply supplied this frame's lists.
    std::vector<std::vector<uint32_t>> latch_batches;bool batches_applied{};std::shared_ptr<sevk_jobs::Group> membership_job;
    // Plan 4 milestone 2: Build queues the next frame's inputs here (scene calls, alongside a recording); begin_frame
    // latches them into frame/views/view_count, and copies the actor rows the recording's batch lists read.
    SevkOpaqueFrame next_frame{};std::vector<SevkOpaqueView> next_views;uint32_t next_view_count{};bool next_ready{};
    std::vector<SevkOpaqueActor> rec_actors;std::vector<uint64_t> rec_versions;
    // Two build stages: frame N latches at its world queue into queued[submission] (the recording applies it when it
    // starts), and Build's committed rows into the latched mirror that begin_frame copies into the slot. One build
    // thread latches and applies at begin_frame.
    struct Queued {bool ready{};SevkOpaqueFrame frame{};std::vector<SevkOpaqueView> views;uint32_t view_count{};std::array<uint32_t,64> view_map{};std::vector<SevkOpaqueActor> actors;std::vector<uint64_t> versions;
        std::vector<std::vector<uint32_t>> batches;bool batches_ready{};};
    std::array<Queued,2> queued;std::vector<SevkOpaqueActor> latched_actors;std::vector<uint64_t> latched_versions;gpu_opaque::AppearanceArena latched_objects;bool latched{},latch_unbegun{};
    std::vector<gpu_opaque::FamilyBatches> recording_families;
    gpu_opaque::RecordingMembershipCache recording_membership;
    gpu_opaque::RecordingBatchCache recording_batch_cache;
    gpu_opaque::StockMainOrder stock_main_order;
    uint64_t run_plan_revision{};uint32_t run_plan_view{},run_plan_view_count{};bool run_plan_valid{};
};
struct OpaqueStockState {
    struct Pipeline {VkPipeline back{},no_cull{};VkPipelineLayout layout{};bool velocity{};};
    std::array<Pipeline,28> newer;std::array<Pipeline,2656> older;
    VkDescriptorSetLayout indexed_layout{};VkDescriptorPool pool{};
    std::array<std::array<VkDescriptorSet,2>,2> indexed_sets{};
    std::array<bool,2> materials_dirty{true,true};std::array<std::vector<uint32_t>,2> material_updates;
    // Texture slots the pool and its sets were allocated for; they are rebuilt when a publication changes it.
    uint32_t pool_slots{};
    struct Batch {SevkOpaqueStockBatch input;VkBuffer vertices{},indices{};};
    struct Geometry {uint64_t id,stamp;VkBuffer vertices,indices;VkDeviceSize vertex_offset,index_offset;};
    std::vector<Batch> batches;std::vector<Geometry> geometry;
    std::unordered_set<uint64_t> geometry_ids; // the meshes `geometry` lists
    // Removed meshes the published topology still lists, freed by the first publication that no longer does
    // (release_held_meshes): in-place membership keeps a family's geometry after its last actor left.
    std::unordered_map<uint64_t,uint64_t> held;uint64_t held_bytes{},held_floor{};
    uint64_t validated_geometry_stamp{},validated_mesh_revision{};
    bool geometry_validated{};
    bool ready{};
};
struct IndexedMotionState {
    struct Actor {uint64_t key{};std::array<float,12> rows{};uint32_t source_first{},source_count{},type{};float fade{};bool active{};};
    // Last frame's actors by GPU-scene actor index (slots keep their index between frames); the key
    // (owner, generation) confirms a slot still holds the same actor. Swapped, never reallocated.
    std::vector<Actor> actors,previous_actors;std::unordered_map<uint64_t,uint32_t> moved;
    // Per-family geometry class and distance-fade flag, rebuilt only when opaque_family_epoch or the sizes change.
    std::vector<uint32_t> family_type;std::vector<uint8_t> family_fade;uint64_t family_epoch=UINT64_MAX;size_t family_parts{},family_batches{};
    std::shared_ptr<const std::vector<uint8_t>> sources,uploaded_sources[2];
    Buffer previous_rows[2]{},previous_sources[2]{};VkPipeline pipelines[5]{};
    uint64_t frame=UINT64_MAX,source_epoch=UINT64_MAX;
    // GPU-built history (gpu_opaque_reference_motion_cs): frame F reads history[written] and writes
    // history[written^1]; hashes resolve actors that changed index. Families are per slot.
    struct Gpu {Buffer history[2]{},hash[2]{},families[2]{};uint32_t count[2]{},mask[2]{};uint64_t families_epoch[2]{UINT64_MAX,UINT64_MAX};
        uint32_t written{};uint64_t frame=UINT64_MAX,family_revision{};bool ready{};VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{};
        std::vector<std::pair<uint64_t,Buffer>> retired;} gpu;
};
struct GpuResidentState {uint64_t publications{},frames{};gpu_scene::Registry registry;gpu_scene::Upload upload;uint64_t topology{},revision{};bool published{};std::array<uint32_t,64> view_map{},next_view_map{};std::vector<SevkPassQuery> queries;std::unordered_map<uint64_t,std::vector<uint32_t>> group_actors;
    std::array<uint64_t,5> topology_counts{};
    // In-place membership (gpu_scene_place_members): published slots no registered actor occupies, source rows
    // in use (the rest of the published source table is spare), and counters.
    std::vector<uint32_t> free_slots;uint32_t source_used{};uint64_t placed{},tombstoned{},placement_fallbacks{},repartitions{},appended_families{},appended_sources{};
    // Spare source-row reserve multiplier, doubled by a publication that follows running out of rows.
    uint32_t source_spare_scale=1;bool source_rows_exhausted=false;
    // Published slots referencing each placed source; a source that drops to none retires its rows into source_rows
    // (gpu_source_rows.h), which later sources reuse. reused_sources counts sources placed into reclaimed rows.
    std::unordered_map<const gpu_scene::Source*,uint32_t> source_refs;std::vector<std::shared_ptr<const gpu_scene::Source>> source_unrefs;gpu_scene::SourceRows source_rows;uint64_t retired_sources{},reused_sources{};
    std::unordered_map<uint64_t,uint32_t> actor_indices;
    // Hash maps: every moved actor looks up both each frame (a few hundred on Pertam), and an ordered map's walk over
    // scattered nodes cost more than the rest of its staging. Neither is iterated.
    std::unordered_map<std::shared_ptr<const gpu_scene::Family>,uint32_t> family_indices;
    std::unordered_map<std::shared_ptr<const gpu_scene::Source>,uint32_t> source_offsets;
};
// host/stamp: the constants' host copy and a change stamp, for the resident view's bindless table (prepare_voxel_resident
// never reads the mapped block back).
struct VoxelMaterial { Buffer constants; uint64_t arrays[3]{},random{}; std::vector<uint8_t> host; uint64_t stamp{}; };
struct WorldRecipe;
struct WorldDraw {WorldRecipe* recipe{};uint32_t recipe_generation{};bool undithered{};uint8_t resident_cascades{}; SevkWorldDraw packet{}; uint32_t object_at{}, object_n{}, instance_at{}, instance_n{}, gpu_object_at{},main_order{},main_part{},owner{};SevkOldPartOrder old_order{}; Mesh* geometry{}; VkDescriptorSet material{}; };
struct WorldSetKey {
    uint64_t a,b,c,d,e,f; uint32_t bytes, kind;
    bool operator==(const WorldSetKey& other) const { return a==other.a && b==other.b && c==other.c && d==other.d && e==other.e && f==other.f && bytes==other.bytes && kind==other.kind; }
};
struct WorldSetHash { size_t operator()(const WorldSetKey& key) const noexcept { size_t h=0; auto mix=[&](uint64_t value){ h^=std::hash<uint64_t>{}(value)+0x9e3779b9+(h<<6)+(h>>2); }; mix(key.a);mix(key.b);mix(key.c);mix(key.d);mix(key.e);mix(key.f);mix((uint64_t(key.bytes)<<32)|key.kind); return h; } };
struct WorldSlot { uint64_t material_epoch=1,material_revision=0;Buffer frame,projections,objects,instances,point_lights,tiles,spots,glue,dimensions,history_projection,history_instances;uint64_t instance_bytes_used{},history_instance_bytes{};
    // Host copies of the bytes uploaded to frame/projection/object/instance
    // memory. That memory may be uncached device-local BAR; CPU readers
    // (motion history, spot fade hashing) must never read it back.
    std::vector<uint8_t> host_frame,host_objects,host_instances;std::array<uint8_t,64> host_projection{};bool host_projection_valid{};
    uint32_t tile_list_tiles{},tile_list_points{},tile_list_capacity{}; VkDescriptorPool pool{}, material_pool{}; std::unordered_map<WorldSetKey,VkDescriptorSet,WorldSetHash> material_cache,probe_materials; std::unordered_set<uint64_t> dirty_textures,dirty_arrays,dirty_voxels; bool material_stale=false;std::vector<uint64_t> object_versions;
    Buffer light_tile_gpu,light_tile_readback,light_tile_constants;uint64_t tile_frame{},tile_epoch{};uint32_t tile_count{},tile_points{};bool tile_pending{};
};
struct AtmosphereLut { Image image; std::array<uint8_t,48> parameters{}; bool initialized{},dirty{}; };
struct EnvironmentState {
    VkShaderModule stages[10]{}; VkDescriptorSetLayout layouts[4]{}; VkPipelineLayout pipeline_layouts[4]{}; VkPipeline pipelines[4]{},other_hdr[4]{};
    Buffer constants[2]{}; std::unordered_map<uint64_t,AtmosphereLut> luts; std::vector<SevkEnvironmentDraw> draws;
    VkDescriptorSetLayout foliage_layout{};VkPipelineLayout foliage_pipeline_layout{};VkPipeline foliage_pipelines[2]{};
    Buffer foliage_objects[2]{},foliage_materials[2]{}; std::vector<SevkFoliageDraw> foliage_draws;std::array<uint8_t,4096> foliage_table{};
    SevkEnvironmentStats stats{sizeof(SevkEnvironmentStats),SEVK_ABI_VERSION};
};
struct RecipeDependency {uint32_t kind;uint64_t id;bool operator==(const RecipeDependency& b)const{return kind==b.kind&&id==b.id;}};
struct RecipeDependencyHash {size_t operator()(const RecipeDependency& k)const noexcept{return std::hash<uint64_t>{}(k.id)^(size_t(k.kind)*0x9e3779b9u);}};
// Recipes that use one resource, unordered; each recipe keeps its slot here, so removal is a swap with the last entry.
// A bucket is erased once empty, and no recipe then points at it.
struct RecipeBucket {std::vector<uint32_t> recipes;};
struct RecipeDependencyRef {RecipeDependency dep;RecipeBucket* bucket;uint32_t slot;};
// cell_owned: registered by a defined voxel commit for one cell part; only that cell refers to it, so the cell retires it.
struct WorldRecipe {uint32_t index=UINT32_MAX;std::vector<RecipeDependencyRef> dependencies;SevkWorldDraw packet{};Mesh* geometry{};uint32_t generation{};bool alive{},valid{},cell_owned{};uint64_t arrays[3]{},random{};
    // Plan 2 D2: the recording thread writes the material cache per draw while Build reads packet and geometry for
    // the next frame's draws; its own cache line keeps those writes from invalidating the lines Build reads.
    alignas(64) std::array<VkDescriptorSet,2> materials{};std::array<uint64_t,2> material_epochs{};};
struct ModelPart {WorldRecipe* recipe{};uint32_t generation{};std::vector<uint8_t> constants;uint32_t view_flags{};SevkOldPartOrder old_order{};};
struct ModelDefinition {uint32_t generation{};std::vector<ModelPart> parts;};
struct ModelGroupKey {uint64_t model;uint32_t flags,cascades,cell;int32_t x,y,z;uint32_t main_order{};bool operator==(const ModelGroupKey&)const=default;};
struct ModelGroupHash {size_t operator()(const ModelGroupKey& k)const noexcept{size_t h=std::hash<uint64_t>{}(k.model);for(auto v:{k.flags,k.cascades,k.cell,uint32_t(k.x),uint32_t(k.y),uint32_t(k.z),k.main_order})h^=size_t(v)+0x9e3779b9+(h<<6)+(h>>2);return h;}};
struct ModelGroup {ModelGroupKey key{};uint64_t frame{};uint32_t count{},order{};float origin[3]{},radius{};std::vector<uint8_t> instances;};
struct ModelState {std::deque<ModelDefinition> definitions;uint32_t generation{};uint64_t frame{},resident_bytes{};std::unordered_map<ModelGroupKey,uint32_t,ModelGroupHash> lookup;std::deque<ModelGroup> groups;std::vector<uint32_t> active;std::vector<WorldDraw> merged;SevkModelGroupStats stats{sizeof(SevkModelGroupStats),SEVK_ABI_VERSION};};
struct RayBlas { uint64_t stamp{}; uint32_t primitives{}; VkBuffer vertex{}, index{}; VkDeviceSize vertex_offset{}, index_offset{}; VkAccelerationStructureKHR handle{}; Buffer storage{}; };
struct RayRetired { uint64_t completion{}; VkAccelerationStructureKHR handle{}; Buffer storage{}; };
struct RayState {
    bool supported{}, hdr_storage{}, visibility_storage{}, shader_attempted{};
    VkDeviceSize scratch_alignment=256;
    uint32_t max_primitives{}, max_instances{}, refused{}, shader_ready{};
    uint64_t builds{}, dispatches{}, geometry_stamp{1}, scratch_completion{}, instance_completion{}, uniform_completion{}, tlas_completion{};
    std::mutex mutex;
    SevkRayOptions options{};
    std::unordered_map<uint64_t, RayBlas> blas;
    std::vector<RayRetired> retired;
    VkAccelerationStructureKHR tlas{};
    Buffer tlas_storage{}, scratch{}, instances{}, uniforms{};
    VkDescriptorSetLayout layout{}; VkPipelineLayout pipeline_layout{}; VkPipeline pipeline{};
    VkDescriptorPool pool{}; VkDescriptorSet sets[2]{}; VkShaderModule module{};
};
struct LightTileState {
    bool requested{};
    VkDescriptorSetLayout layout{};
    VkPipelineLayout pipeline_layout{};
    VkPipeline pipeline{};
    uint64_t epoch=1;
    uint32_t points{};
    SevkLightTileStats stats{sizeof(SevkLightTileStats),SEVK_ABI_VERSION};
};
// One published submission stays immutable while the next queue fills the other.
// Queue still refuses to run during recording, so the published slot cannot move under a recorder.
// Plan 2 D2: the two submissions sit side by side; recording bumps one's counters per draw while Build queues the
// other, so each starts on its own cache line.
struct alignas(64) WorldSubmission {
    std::unordered_map<uint32_t,uint32_t> main_owner_orders;
    uint32_t queue_us{};
    bool queued{};
    std::vector<WorldDraw> draws;
    std::vector<uint8_t> draw_objects;
    WorldInstanceArena instances;
    alignas(16) std::array<uint8_t,1280> frame{};
    std::array<float,16> projection{},inverse{};
    std::vector<uint32_t> object_offsets,instance_offsets,order,main_selection;
    std::array<std::vector<uint32_t>,8> cascade_casters;
    std::vector<VkDescriptorSet> materials;
    std::vector<WorldIndirectPlan::Packet> indirect_packets;
    std::vector<WorldIndirectPlan::Command> indirect_commands;
    std::array<WorldIndirectPlan,9> indirect_plans;
    std::array<uint32_t,9> indirect_bases{};
    // Voxel draw-index tables (emit_voxels_into): one VkDrawIndexedIndirectCommand per voxel draw from draw voxel_first,
    // instanceCount 0 for draws outside the main G-buffer; voxel_run_end[k] is the last relative draw its run may
    // cover (UINT32_MAX: not a run member). Cleared with the draws.
    uint32_t voxel_first{};std::vector<WorldIndirectPlan::Command> voxel_commands;std::vector<uint32_t> voxel_run_end;
    // Resident voxel main view (default; SE_VULKAN_VOXEL_BINDLESS=0 turns it off; emit_voxels_into): the main-view parts of resident cells,
    // copied from their cells' resident commands into one stream per bucket (pipeline, early, geometry page), in record
    // order; their per-part draws carry 4096 (outside main) and stay for shadows, probes and spot shadows.
    // voxel_resident_set_draw names a voxel draw whose material set binds set 0 (frame, samplers, random texture).
    struct VoxelResidentBucket{uint32_t pipeline;bool early;VkBuffer vertices,indices;uint32_t first,count;};
    std::vector<WorldIndirectPlan::Command> voxel_resident_commands;std::vector<uint32_t> voxel_resident_draws;std::vector<VoxelResidentBucket> voxel_resident_buckets;uint32_t voxel_resident_set_draw=UINT32_MAX;
    // Resident voxel cascades (default with the resident main view; SE_VULKAN_VOXEL_SHADOW_RESIDENT=0 turns them off):
    // the cascade parts of resident cells, one stream per bucket (cascade, shadow pipeline, geometry page). Their draws
    // carry the cascades in resident_cascades and leave those cascades' caster lists. firstInstance = object offset / 16.
    struct VoxelShadowBucket{uint32_t cascade,pipeline;VkBuffer vertices,indices;uint32_t first,count;};
    std::vector<WorldIndirectPlan::Command> voxel_shadow_commands;std::vector<uint32_t> voxel_shadow_draws;std::vector<VoxelShadowBucket> voxel_shadow_buckets;uint32_t voxel_shadow_set_draw=UINT32_MAX;
    SevkQueueWorkStats queue_work{sizeof(SevkQueueWorkStats),SEVK_ABI_VERSION};
    SevkQueueValidationStats validation_stats{sizeof(SevkQueueValidationStats),SEVK_ABI_VERSION};
    SevkRecipeStats recipe_stats{sizeof(SevkRecipeStats),SEVK_ABI_VERSION};
};
struct WorldState {ModelState models;
    bool lighting_diagnostics{};Image lighting_stages[3]{},lighting_terms[7]{};VkPipeline lighting_terms_pipeline{};VkSampler lighting_terms_sampler{};uint32_t lighting_stage_width{},lighting_stage_height{},lighting_stage_valid{};VkFormat lighting_stage_format{};
    // Compact per-recipe summary the world intake checks handles and spans against: the full records are
    // large and scattered, so a 3,000-draw scan of them is cache-bound.
    // vx_*: a valid voxel recipe's resident indirect command (bindless default, brief_recipe): index count, first
    // index and vertex offset inside its geometry pages, its pages and pipeline, and its material group's bindless slot.
    struct RecipeBrief {uint32_t generation{},object_bytes{};bool alive{},valid{},instanced{},decal{};
        bool vx_resident{};uint8_t vx_group{};uint16_t vx_pipeline{};uint32_t vx_count{},vx_first{};int32_t vx_vertex{};VkBuffer vx_vertices{},vx_indices{};};std::vector<RecipeBrief> recipe_brief;
    std::deque<WorldRecipe> recipes;std::vector<uint32_t> free_recipes;std::unordered_map<RecipeDependency,RecipeBucket,RecipeDependencyHash> recipe_dependencies;uint32_t recipe_live{},recipe_registered{},recipe_retired{};
    bool parallel_cascades{};
    bool parallel_queue{};
    uint64_t sort_verify_mismatches{};VkCommandPool cascade_pools[2][8]{};VkCommandBuffer cascade_commands[2][8]{};VkCommandPool cascade_chunk_pools[2][8][3]{};VkCommandBuffer cascade_chunk_commands[2][8][3]{};uint32_t cascade_chunks[8]{};
    VkDescriptorPool cascade_descriptor_pools[2][8]{};
    // Spot-shadow scope contents recorded by worker k into its own pool.
    // Stable main order: pass-owned actors' group orders, kept across frames and updated only when an
    // actor's pass commit changes. Frame owner orders take precedence.
    std::unordered_map<uint32_t,uint32_t> resident_main_owners;
    uint64_t resident_main_order_revision{};
    bool parallel_spots{};uint32_t spot_tasks{};
    VkCommandPool spot_pools[2][8]{};std::vector<VkCommandBuffer> spot_commands[2][8];uint32_t spot_used[2][8]{};
    // Parallel NEW main recording (SE_VULKAN_PARALLEL_MAIN): one pool and secondary per worker per slot.
    VkCommandPool main_pools[2][4]{};std::vector<VkCommandBuffer> main_commands[2][4];uint32_t main_tasks{};
    // OLD main phases recorded on workers: own pools (NEW main resets its pools in the same frame), one buffer per use.
    VkCommandPool old_main_pools[2][4]{};std::vector<VkCommandBuffer> old_main_commands[2][4];uint32_t old_main_uses{};uint64_t old_main_frames{},old_main_tasks{};
    // Object/instance upload copies overlap material lookup and the draw sort.
    bool parallel_upload{};
    uint32_t active_submission{};
    std::array<WorldSubmission,2> submissions{};
    // Early release: recording (its thread and its job workers) keeps the submission it records, while scene
    // calls (tl_scene_side) queue the next one. recording_submission is -1 outside a pipelined recording.
    static inline thread_local bool tl_scene_side=false;
    int32_t recording_submission=-1;
    WorldSubmission& current(){return recording_submission>=0&&!tl_scene_side?submissions[recording_submission]:submissions[active_submission];}
    const WorldSubmission& current() const{return recording_submission>=0&&!tl_scene_side?submissions[recording_submission]:submissions[active_submission];}
    uint32_t cascade_tasks{},cascade_task_commands{};uint64_t sort_reuses{},parallel_main_frames{};
    WorldObjectRecords object_records;bool retained_objects{};uint64_t object_uploaded_bytes{};
    bool geometry_arena_requested{};
    std::vector<GeometryPage> vertex_pages,index_pages;
    bool indirect_requested{},indirect_supported{};uint32_t indirect_limit=1;
    SevkIndirectStats indirect_stats{sizeof(SevkIndirectStats),SEVK_ABI_VERSION};
    Buffer indirect_buffers[2];
    // Voxel draw-index twins: set 3 holds the frame's object buffer (sets 1 and 2 empty); one command buffer per slot.
    VkDescriptorSetLayout voxel_objects_layout{},voxel_empty_layout{};VkPipelineLayout voxel_indexed_layout{},voxel_velocity_layout{};Buffer voxel_commands[2];
    bool voxel_indexed_requested{};VkDescriptorSet voxel_objects_set{};
    // The last installed draw-index twin modules of pipelines 20 and 21 (init_world_voxel_indexed): a stock-restore
    // geometry generation rebuilds 20/21 without twins, and post_activate_pending reinstalls them from these.
    // Index 0-3: pipelines 20, 21, 52, 53 (voxel_twin_index).
    std::array<std::vector<uint8_t>,4> voxel_twin_vertex,voxel_twin_pixel;
    // Resident voxel main view (default; SE_VULKAN_VOXEL_BINDLESS=0 turns it off): bindless material groups. A voxel material id takes a
    // slot (0..127) while it lives; each world slot keeps its own set 3 (objects, the slots' arrays at binding 129 as
    // slot*3+role, their constants at binding 130) and constants copy, refreshed at prepare when the table changed.
    bool voxel_resident_requested{};uint64_t voxel_bindless_version=1;std::unordered_map<uint64_t,uint32_t> voxel_bindless_slots;std::array<uint64_t,128> voxel_bindless_ids{};uint32_t voxel_bindless_used=0;
    VkDescriptorPool voxel_resident_pool{};VkDescriptorSet voxel_resident_sets[2]{};Buffer voxel_resident_constants[2],voxel_resident_streams[2],voxel_shadow_streams[2],voxel_previous_objects[2];bool voxel_shadow_requested{};uint64_t voxel_resident_versions[2]{};std::array<uint64_t,128> voxel_resident_stamps[2]{};uint64_t voxel_material_stamp{};
    bool texture_validation_cache{};
    std::unordered_set<uint64_t> shadow_alpha_textures;
    VkDescriptorSetLayout material_layout{},light_layout{},spot_layout{}; VkPipelineLayout material_pipeline_layout{},light_pipeline_layout{},spot_pipeline_layout{};
    uint32_t distance_fade_at=UINT32_MAX;
    std::array<WorldPipeline,3408> pipelines{}; std::array<VkPipeline,4> lights{},other_hdr_lights{}; VkPipeline compose{},resolve{};
    VkFormat hdr_format=VK_FORMAT_R16G16B16A16_SFLOAT;
    VkDescriptorSetLayout copy_layout{};VkPipelineLayout copy_pipeline_layout{};VkPipeline copy_pipelines[2]{};std::vector<AtlasTransient> atlas_transients;
    VkShaderModule fullscreen{}; Buffer quad{}; Image dither{},ambient{},black{};
    std::vector<VkVertexInputAttributeDescription> fullscreen_attributes; VkFormat compose_format{};
    std::array<WorldSlot,2> slots{}; std::array<Image,4> gbuffer{}; Image hdr{},shadows{},motion{};
    uint32_t motion_w{},motion_h{}; bool motion_sampled{},motion_have_signature{}; uint64_t motion_signature{};
    VkPipeline motion_pipe[5]{}; VkPipelineLayout motion_layout{}; VkDescriptorSetLayout motion_set_layout{},motion_palette_layout{};
    VkDescriptorPool motion_pool{}; VkDescriptorSet motion_sets[2]{},motion_palette_sets[2]{}; Buffer motion_palettes[2]{}; uint32_t motion_palette_stride{};
    struct AttachTarget { Image image{};uint64_t produced_epoch{}; uint32_t format=0xFFFFFFFFu,w{},h{}; bool sampled{},live{},declared{}; VkPipeline pipe[4]{},indexed_pipe[5]{}; };
    AttachTarget attach[3]{}; VkPipelineLayout attach_layout{}; VkDescriptorSetLayout attach_set_layout{}; VkDescriptorPool attach_pool{}; VkDescriptorSet attach_sets[2]{};
    VkPipelineLayout attach_indexed_layout{};VkDescriptorSetLayout attach_indexed_inputs{};VkDescriptorPool attach_indexed_pool{};VkDescriptorSet attach_indexed_sets[2]{},motion_indexed_sets[2]{};
    std::unordered_map<uint64_t,Mesh> meshes;std::unordered_map<uint64_t,Image> cubes,arrays;std::unordered_map<uint64_t,VoxelMaterial> voxel_materials;
    uint64_t voxel_frames{},voxel_draws{};
    uint64_t skybox{},probe_skybox{};uint32_t width{},height{};VkDeviceSize alignment{};
    bool initialized{};
};
static_assert(sizeof(SevkGBufferVertex)==48 && sizeof(SevkGBufferDraw)==168 && sizeof(SevkGBufferStats)==48);
static_assert(sizeof(SevkVertex) == 32 && sizeof(SpritePush) == 96 && sizeof(MeshPush) == 112);
static_assert(sizeof(SevkSprite) == 88 && sizeof(SevkFrameInfo) == 144);
static_assert(sizeof(SevkDrawMesh) == 152 && sizeof(SevkLight) == 64);

struct TransparentDraw {SevkTransparentDraw packet{};std::vector<uint8_t> object,instances;};
struct OutputBillboardProgram {VkShaderModule vs{},ps{};std::vector<VkVertexInputAttributeDescription> attributes;VkPipeline pipeline{},ldr_hdr{};VkFormat format{};VkPipelineLayout layout{};};
struct TransparencyState { VkDescriptorSetLayout layout{},resolve_layout{};VkPipelineLayout pipeline_layout{},resolve_pipeline_layout{};WorldPipeline glass[10]{},glass_depth[10]{},glass_culled[10]{},glass_depth_culled[10]{},glass_depth_old[10]{};Image glass_layers[2]{};VkSampler point_sampler{};bool layers_initialized[2]{};VkPipeline billboards[32]{},other_hdr_billboards[32]{},top_billboards[32]{},other_hdr_top_billboards[32]{},ldr_billboards[32]{};OutputBillboardProgram output_billboards[32]{};Image output_depth{};uint32_t output_width{},output_height{};bool output_depth_ready{};float custom_projections[512]{};VkImageView ldr_view{};VkImage ldr_image{};VkDescriptorSetLayout billboard_layout{};VkPipelineLayout billboard_pipeline_layout{};Buffer billboard_vertices[2]{},billboard_data[2]{},billboard_projections[2]{},billboard_indices{};std::vector<SevkBillboardDraw> billboard_draws;VkPipeline resolve{},other_hdr_resolve{};Image accum{},coverage{},csm{};Buffer objects[2]{},materials[2]{},instances[2]{},shadow_constants[2]{};std::vector<TransparentDraw> draws;uint32_t width{},height{};bool initialized{};SevkTransparencyStats stats{sizeof(SevkTransparencyStats),SEVK_ABI_VERSION};};
struct ParticleStage {VkShaderModule module{};VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{};std::vector<std::pair<uint32_t,VkDescriptorType>> bindings;};
struct ParticleState {ParticleStage stages[10]{};Buffer particle{},dead{},alive[2]{},counters[4]{},draw_args{},sim_args{},active{};VkBufferView draw_view{},sim_view{};Buffer emitters[2]{},emit_constants[2]{},readback[2]{},indices{};std::vector<uint8_t> packet;uint32_t count{},index{};uint64_t atlas{};uint64_t generation_token[2]{},generation_completion[2]{};uint32_t generation_frame[2]{},generation_sim[2]{};bool generation_pending[2]{},generation_draw[2]{};bool initialized{},reset{},queued{},readback_valid[2]{};uint32_t capacity{render_limits::default_particles};SevkParticleStats stats{sizeof(SevkParticleStats),SEVK_ABI_VERSION};};
struct ShadingRateState {VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{};VkDescriptorPool pool{};VkDescriptorSet sets[2]{};Buffer counts[2]{},tallies[2]{};bool counted[2]{};Image image{};uint32_t width{},height{},texel{16};float threshold{.05f};bool supported{},enabled{},upscaled{},ready{};VkRenderingFragmentShadingRateAttachmentInfoKHR info{};struct{uint64_t built_frames{},attached_frames{};uint32_t tiles[4]{};} stats;};
struct FlareState {VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{};Buffer queries[2]{},results[2]{},constants[2]{},readback[2]{};std::vector<SevkFlareQuery> packet;std::vector<SevkFlareRasterQuery> raster_packet;std::vector<SevkFlareResult> completed;float projection[16]{};uint32_t counts[2]{};bool valid[2]{};} ;
struct DecalBatch {uint32_t role{};uint64_t textures[4]{};std::vector<uint32_t> draws;};
struct DecalBatchKey {uint32_t role{};uint64_t textures[4]{};bool operator==(const DecalBatchKey& o)const{return role==o.role&&!std::memcmp(textures,o.textures,32);}};
struct DecalBatchKeyHash {size_t operator()(const DecalBatchKey& k)const{uint64_t h=k.role*0x9E3779B97F4A7C15ull;for(uint64_t t:k.textures)h=(h^t)*0x100000001B3ull;return size_t(h^(h>>29));}};
// open: the batch still being filled for each role and texture set (prepare_decals).
struct DecalState {VkPipeline pipelines[9]{};VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};Buffer constants[2]{},indices{};Image normals{};uint32_t width{},height{};bool initialized{};std::vector<SevkDecalDraw> draws;std::vector<DecalBatch> batches;std::unordered_map<DecalBatchKey,uint32_t,DecalBatchKeyHash> open;};
struct PostImage {Image image;uint32_t width{},height{};VkImageLayout layout{};VkFormat format{};bool armed{};};
struct NativeCatalogResource {uint32_t binding{},dim{},arrayed{},depth{},number{};VkDescriptorType type{};bool owner_input{};};
struct PostStage {uint64_t generation{},executions{},last_completion{};uint32_t last_frame{};VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{},other_hdr{};std::vector<std::pair<uint32_t,VkDescriptorType>> bindings;std::vector<NativeCatalogResource> catalog;uint32_t storage_format{};bool compute{},probe_full_view{},track_geometry{true};WorldPipeline geometry{};std::vector<VkPipeline> pipelines;std::vector<VkShaderModule> modules;std::vector<VkVertexInputAttributeDescription> attributes;};
struct ShadowUsageView {Buffer gpu,readback,screen;bool pending{};};
struct ShadowUsageState {PostStage stage;ShadowUsageView views[2][19];uint32_t pixels[19][8]{};uint64_t completion[19]{},latest{};bool enabled{};};
struct PostCandidate {uint64_t expected{};VkFormat format{};std::vector<std::pair<uint32_t,PostStage>> stages;};
struct PostState {VkImageView tone_bloom{};bool grading{},display_graded{};PostImage tone_hdr{},fxaa_hdr{},chromatic_hdr{};uint64_t revision{},next_generation{},pending{};std::map<uint64_t,PostCandidate> candidates;std::vector<std::pair<uint64_t,PostStage>> retired;std::vector<PostStage> geometry,cells,gpu_new,gpu_old;PostStage oit{},stages[144]{},lighting[4]{},atmosphere[3]{},foliage[5]{},decals[10]{},particles[10]{},transparent[40]{},billboards[65]{};PostImage shadow_blur{},exposure[2]{},half{},bloom_down[11]{},bloom_up[10]{},tone{},fxaa{},chromatic{},ao{},ao_blur{};PostImage* output{};PostImage* after_tonemap{};Buffer constants[2]{},histogram{};VkSampler point{};VkPipeline compose{},compose_color{};VkFormat compose_format{};uint32_t width{},height{},exposure_index{};SevkPostprocessConfig config{};SevkPostprocessStats stats{sizeof(SevkPostprocessStats),SEVK_ABI_VERSION};};
struct GpuOwnerRow {uint32_t module{},first{},capacity{},frame{};uint64_t generation{};uint32_t condition=UINT32_MAX,count_index=UINT32_MAX;};
struct GpuOwnerSlot {Buffer ranges{},work{},readback{};std::vector<GpuOwnerRow> rows;uint64_t completion{};bool pending{};};
struct GpuOwnerState {PostStage reduction{};GpuOwnerSlot slots[2];std::vector<std::pair<uint64_t,GpuOwnerSlot>> retired;bool enabled{};};
struct GBufferVelocityConstants {float view_proj[16],prev_view_proj[16],size[2],inv_size[2];uint32_t prev_count,has_history,has_prev_world,bone_count;float rows[3][4];uint32_t instance_base,probe_mode;float padding[2],camera_delta[3],tail;};
static_assert(sizeof(GBufferVelocityConstants)==240,"AnomalyVelocity cbuffer layout");
constexpr uint32_t kSkinPaletteBones=60,kSkinPaletteBytes=kSkinPaletteBones*64;
struct GBufferVelocityState {VkDescriptorSetLayout empty{},layout{};VkPipelineLayout pipeline_layout{};Buffer constants[2]{},probe{},prev_world{},prev_bones{},palettes[2]{};VkDescriptorSet set{},gpu_set{};uint32_t stride{},cursor{},capacity{},gpu_offset{},attachments{},palette_stride{},palette_cursor{},palette_capacity{};bool frame{},history{},indexed_prepared{},indexed_ready{},camera_valid{};double camera[3]{};float camera_delta[3]{};uint32_t voxel_offset{};bool voxel_resident{};};
struct HbaoState {SevkHbaoConfig config{};PostImage depth{},normal{},aoz[2]{};Image quarter_depth{},quarter_ao{};VkImageView depth_views[16]{},ao_views[16]{};Buffer constants[2]{};VkSampler border{};uint32_t width{},height{};bool initialized{},jitter_provided{};float jitter[64]{};};
struct ProbeCube {Image image;std::vector<VkImageView> views;};
struct ProbeState {uint64_t atmosphere_id{};float atmosphere_intensity{},atmosphere_desaturation{},sun_direction[3]{};Buffer atmosphere[2][6]{},atmosphere_view[2][6]{};VkDescriptorSetLayout material_layout{};VkPipelineLayout material_pipeline_layout{};PostStage stages[4]{};ProbeCube original[2],filtered[2],final[2];Image depth[6]{};Buffer frame[2][6]{},projection[2][6]{},forward_projection[2][6]{},constants[2][6]{};SevkProbeConfig config{};SevkProbeStats stats{sizeof(SevkProbeStats),SEVK_ABI_VERSION};uint32_t resolution{},mips{},skip_levels{},face{},stage{},work_face{},blend_kind{};bool initialized{},ready{};};
struct HighlightState {VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline compose{},compose_hdr{};PostImage raw{},overlap{},blur[2]{},composed{};Buffer colors[2]{},constants[2]{};std::vector<SevkHighlightDraw> draws;SevkHighlightStats stats{sizeof(SevkHighlightStats),SEVK_ABI_VERSION};};
struct SpotState {uint64_t fade_static[64]{},fade_dynamic[64]{},fade_valid{};VkDescriptorSetLayout copy_set_layout{};VkPipelineLayout copy_layout{};VkDescriptorPool copy_pool{};VkPipeline copy_pipeline{};VkDescriptorSet copy_sets[2][64]{};std::array<std::vector<uint32_t>,64> static_casters,dynamic_casters;std::vector<SevkSpot> config;std::unordered_set<uint64_t> exclusions;Image images[64]{},frozen[64]{};uint32_t sizes[64]{},frozen_sizes[64]{},resolution{512};uint8_t frozen_ready[64]{};VkImageLayout frozen_layout[64]{};uint64_t static_dirty{~0ull},dynamic_dirty{};SevkSpotStats stats{sizeof(SevkSpotStats),SEVK_ABI_VERSION};};
struct OcclusionState {VkDescriptorSetLayout layout{};VkPipelineLayout pipeline_layout{};VkPipeline pipeline{};VkQueryPool pool{};Buffer boxes[2]{},projections[2]{};std::vector<SevkOcclusionDraw> packet,submitted[2];std::vector<SevkOcclusionResult> completed;uint64_t token{},tokens[2]{},completed_token{};bool valid[2]{};SevkOcclusionStats stats{sizeof(SevkOcclusionStats),SEVK_ABI_VERSION};};
struct FsrHeader { uint64_t type; FsrHeader* next; };
struct FsrBackend {
    uint64_t type; FsrHeader* next;
    VkDevice device; VkPhysicalDevice physical; PFN_vkGetDeviceProcAddr get_device_proc;
};
struct FsrCreate {
    uint64_t type; FsrHeader* next;
    uint32_t flags;
    uint32_t max_render_w, max_render_h, max_upscale_w, max_upscale_h;
    void* message;
};
struct FsrResource {
    void* resource;
    uint32_t type, format, width, height, depth, mip_count, flags, usage, state, pad;
};
struct FsrDispatch {
    uint64_t type; FsrHeader* next; void* command;
    FsrResource color, depth, motion, exposure, reactive, transparency, output;
    float jitter_x, jitter_y, mv_x, mv_y;
    uint32_t render_w, render_h, upscale_w, upscale_h;
    uint8_t sharpen; uint8_t pad0[3];
    float sharpness, frame_ms, pre_exposure;
    uint8_t reset; uint8_t pad1[3];
    float near_plane, far_plane, fov, meters;
    uint32_t flags;
};
static_assert(sizeof(FsrBackend) == 40, "FSR Vulkan backend layout");
static_assert(sizeof(FsrCreate) == 48 && offsetof(FsrCreate, max_render_w) == 20 && offsetof(FsrCreate, message) == 40, "FSR create layout");
static_assert(sizeof(FsrResource) == 48 && offsetof(FsrResource, state) == 40, "FSR resource layout");
static_assert(sizeof(FsrDispatch) == 432 && offsetof(FsrDispatch, flags) == 428, "FSR dispatch layout");

struct Renderer {uint32_t recipe_generation=1;
    OcclusionState occlusion;
    std::array<OcclusionState,8> shadow_occlusion;VkPipeline shadow_occlusion_pipeline{};
    SpotState spots;
    HighlightState highlights;
    VkQueryPool timing_pool{};uint32_t timestamp_bits{};float timestamp_period{},render_fraction{1},view_far{1000000};bool timing_valid[2]{};
    struct NgxRuntime {
        bool ready{};
        uint64_t revision{};
        // hard_failed: NGX init was refused (old driver, missing exports, no super sampling). Like DX11 SE-DLSS it is
        // a session-hard miss: no retry until the request changes or the device is recreated.
        bool hard_failed{};
        uint32_t quality{}, flags{}, in_w{}, in_h{}, out_w{}, out_h{}, fail_frames{};
        // preset: model hint applied to caps; feature_preset: hint the live feature was created with.
        uint32_t preset{}, feature_preset{};
        // Motion source of the last evaluate (1 renderer motion, 2 Anomaly velocity); a switch resets history.
        uint32_t mv_source{};
        const char* reset{"none"}; // reason the last evaluate reset history (status only)
        void* feature{}, *caps{}, *eval_params{}, *feature_library{};
        const wchar_t* path_slot{};
        alignas(8) unsigned char info[64]{};
        std::wstring directory, log_path, path_hold;
    };
    NgxRuntime ngx;
    struct FsrRuntime {
        bool ready{}, have_time{};
        uint64_t revision{};
        uint32_t out_w{}, out_h{}, flags{}, fail_frames{};
        void* library{}, *context{}, *create{}, *destroy{}, *dispatch{}, *query{};
        FsrBackend backend{};
        FsrCreate created{};
        std::string directory, version;
        std::chrono::steady_clock::time_point last_time{};
    };
    FsrRuntime fsr;
    // HDR UI transform for the presented HUD: scene paper white x UI gain (scRGB), shoulder, peak (scRGB). Zero disables.
    float hdr_ui[3]{};
    float hdr_ldr_intensity{1.f}; // HdrRender LdrIntensity for emissive LDR billboards under display tenancy
    bool hdr_display_forced{}; // diagnostics: display tenancy without an HDR swapchain
    bool tearing_denied{},tearing_armed{};
    // Upscale owner wrote upscaledColor in the last recorded frame; written by the recording thread after the upscale
    // step and read by guest_refresh_frame for the next frame (guest frame service bit 128).
    std::atomic<bool> upscale_written{};
    uint32_t display_flags{};bool hdr_active{},hdr_denied{},fg_denied{},swap_transfer{},null_descriptors{};uint32_t hdr_probe_frames{};
    std::array<uint64_t,11> opaque_compute_times{};std::array<uint64_t,3> opaque_compute_sizes{};
    SevkResolutionStats resolution_stats{sizeof(SevkResolutionStats),SEVK_ABI_VERSION};
    std::vector<std::pair<uint64_t,VkImageView>> retired_views;
    void retire_image(Image& image){if(image.alias){retire_view(image.view);image={};return;}if(image.handle){Texture t{};t.image=image;retired.push_back({next_completion,t,{}});image={};}}
    void retire_view(VkImageView& view){if(view){retired_views.push_back({next_completion,view});view={};}}
    void sample_timing(uint32_t index){if(!timing_pool || !timing_valid[index])return;uint64_t values[4]{};
        auto result=vkGetQueryPoolResults(device,timing_pool,index*2,2,sizeof(values),values,16,VK_QUERY_RESULT_64_BIT|VK_QUERY_RESULT_WITH_AVAILABILITY_BIT);
        if(result==VK_NOT_READY)return;check(result,"read completed Vulkan timestamps");if(!values[1] || !values[3])return;
        uint64_t mask=timestamp_bits==64?~uint64_t(0):(uint64_t(1)<<timestamp_bits)-1;
        resolution_stats.gpu_ms=float((values[2]-values[0])&mask)*timestamp_period/1000000.f;++resolution_stats.samples;timing_valid[index]=false;
    }
    PostStage stock_shadow;
    ShadowUsageState shadow_usage;
    ProbeState probes;
    HbaoState hbao;
    PostState post;GpuOwnerState gpu_owners;std::mutex gpu_owner_mutex;GBufferVelocityState gbuffer_velocity;bool gbuffer_velocity_supported{};
    // maintenance4 interface widening, and the stock fullscreen VS outputs that fullscreen owners must consume.
    bool interface_widening{};std::vector<StageSlot> fullscreen_outputs;
    // Conditional spot scope of the thread recording it; cascade/pass workers record concurrently.
    inline static thread_local uint32_t gpu_owner_condition=UINT32_MAX;
    FlareState flares;
    ShadingRateState shading_rate;
    // Wave (subgroup) and 16-bit compute for the owned compute shaders (*_wave variants), opt-in with SE_VULKAN_WAVE_COMPUTE=1: on the 5070 Ti it measured no gain (2026-12-21). Off keeps the
    // groupshared variants. wave: compute-stage basic/vote/ballot/arithmetic subgroups with size control and full subgroups,
    // subgroup size 4..64 dividing 64. fp16: shaderFloat16 (half arithmetic in workgroup memory and registers).
    struct {bool wave{},fp16{};uint32_t min_size{},max_size{};} wave_compute;
    DecalState decals;
    ParticleState particles;
    TransparencyState transparency;
    VkInstance instance{}; VkDebugUtilsMessengerEXT debug{}; VkPhysicalDevice physical{}; VkDevice device{};
    VkQueue queue{}; uint32_t queue_family{}; VmaAllocator allocator{};
    std::mutex api_mutex;
    // Pipelined recording: end_frame(N) runs on a worker holding api_mutex
    // while managed frame N+1 continues. Ordinary calls wait for it and then
    // replay deferred calls in issue order; whitelisted void calls queue with
    // copied arguments; a few reads answer from the launch snapshot.
    std::condition_variable_any record_cv;bool record_pending{},record_running{},record_failed{};std::string record_error;sevk_jobs::Stage record_stage;
    // scene: the call touches only render-thread scene state (pass and cell commits), so a scene call may apply
    // it while an early-released recording is still running.
    struct DeferredCall {std::function<int32_t(Renderer&)> fn;bool scene{};};
    // Build capture (Plan 3 milestone 3, SE_VULKAN_BUILD_CAPTURE): while the calling thread captures (stage A), its
    // per-frame inputs (ordinary deferrable calls: setters and queues, plus the world queue's clear) append here in
    // issue order instead of running or deferring; stage B replays them (sevk_replay_build_capture) through the same
    // paths, so they reach the frame stage B finishes. Scene calls (pass and cell commits, preparation, publication)
    // are not captured: stage A owns the scene and issues them in order, as Build does today.
    // Stage gate (Plan 3, after milestone 6): stage A(N+1) takes a ticket when its capture starts. Until stage B(N)
    // reports its world queued (sevk_stage_queued), stage A's deferrable scene calls (the pass-frame clear, pass and
    // cell commits) are held in issue order (tl_stage_held), and its first scene call that needs a result waits; the
    // held calls then run first. So stage A's prologue and traversal run alongside B's QueueWorld. Tickets and
    // reports count captured frames only.
    static inline thread_local uint64_t tl_stage_ticket=0;static inline thread_local std::vector<DeferredCall> tl_stage_held;
    uint64_t stage_a_frames{},stage_gate_waits{},stage_gate_us{},stage_gate_passes{},stage_held_calls{};std::atomic<uint64_t> stage_b_queued{};
    bool stage_gate_closed(uint64_t ticket)const{return stage_b_queued.load(std::memory_order_acquire)+1<ticket;}
    static inline thread_local bool tl_capturing=false;std::vector<DeferredCall> captured;std::deque<std::vector<DeferredCall>> sealed;uint64_t captured_calls{},captured_replays{};
    std::mutex deferred_mutex;bool record_in_flight{};std::vector<DeferredCall> deferred;
    struct ReadSnapshot {SevkWorkStats work{};SevkResolutionStats resolution{};SevkShadowFeedback shadow{};uint32_t cache_mask{},cache_count{};bool cache_valid{};std::vector<SevkOcclusionResult> occlusion;uint64_t occlusion_token{};std::vector<SevkFlareResult> flares;float render_fraction=1;SevkProbeStats probe_stats{sizeof(SevkProbeStats),SEVK_ABI_VERSION};SevkProbeScheduleStats probe_schedule{sizeof(SevkProbeScheduleStats),SEVK_ABI_VERSION};};
    // Phase 4 frame split, milestone 5: the thread whose begin_frame opened the current frame. With the frame gate
    // (SE_VULKAN_FRAME_GATE=1; SE_VULKAN_FRAME_SPLIT=1 turns it on), a call from another thread waits on record_cv
    // until that frame closes instead of meeting an open frame (and throwing on its recording checks). Off by default:
    // one thread already keeps the order, and the census counts calls that would have waited.
    bool frame_gate=env_flag("SE_VULKAN_FRAME_GATE",env_flag("SE_VULKAN_FRAME_SPLIT",false));
    std::thread::id frame_owner{};uint32_t gate_waiters{};uint64_t gate_offowner_calls{},gate_waits{},gate_wait_us{};
    // Two build stages: `recording` stays set until the recording thread ends the command buffer, but once stage B's
    // end_frame_async hands the frame over, stage A runs as the single build thread did during a recording.
    bool frame_gated()const{return recording&&frame_owner!=std::thread::id{}&&frame_owner!=std::this_thread::get_id()&&!tl_recording_thread&&!(build_stages&&(record_pending||record_running));}
    // A frame that failed while open (its launch threw, or its recording failed). Nobody will close it, so the threads
    // waiting for that must go on: they, or the join of the failed thread, then report the error. Holds api_mutex.
    // No later frame opens: this one's acquired image and command buffer were never submitted.
    std::string frame_fault;
    void drop_failed_frame(const std::string& why){
        if(frame_fault.empty())frame_fault=why;
        recording=false;frame_owner={};opaque_reference.latch_unbegun=false;opaque_reference.next_ready=false;
    }
    template<class Ready> void wait_record(std::unique_lock<std::mutex>& lock,Ready ready){
        if(!async_submit_enabled){record_cv.wait(lock,ready);return;}
        // The FIFO never takes api_mutex. Check periodically as well as on its
        // notification, which can race the unlocked-to-wait transition.
        while(!ready()){raise_submit_error();record_cv.wait_for(lock,std::chrono::milliseconds(20));}
        raise_submit_error();
    }
    // Holds api_mutex. Census: an off-owner call meeting an open frame. Gate: wait until no frame is open or recording.
    void pass_frame_gate(std::unique_lock<std::mutex>& lock){
        if(!frame_gated())return;++gate_offowner_calls;if(!frame_gate)return;
        auto at=std::chrono::steady_clock::now();++gate_waiters;struct Leave{uint32_t& n;~Leave(){--n;}} leave{gate_waiters};
        // Two build stages: only stage B's open frame is waited out. The recording it launches is then handled as on
        // one build thread (deferred calls, read snapshots, scene calls after the early release, ordinary calls wait).
        if(build_stages)wait_record(lock,[&]{return !frame_gated();});
        else wait_record(lock,[&]{return !frame_gated()&&!record_pending&&!record_running;});
        uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());++gate_waits;gate_wait_us+=us;
#if defined(_WIN32)
        if(pipeline_census){void* frames[4]{};CaptureStackBackTrace(0,4,frames,nullptr);for(void* frame:frames){auto& site=gate_sites[frame];++site.first;site.second+=us;}}
#endif
    }
    // Two build stages: the deferrable, snapshot and deferrable-scene wrappers wait out stage B's open frame first, so
    // that once it closes they see the recording in flight and take their deferred or snapshot paths.
    bool wait_open_frame(){
        try{if(async_submit_enabled)raise_submit_error();
            if(build_stages){std::unique_lock lock(api_mutex);if(frame_gated()){
                struct Notify{Renderer* r;~Notify(){if(r->gate_waiters)r->record_cv.notify_all();}} notify{this};pass_frame_gate(lock);}}
            return true;
        }catch(const std::exception& e){global_error=e.what();return false;}}
    // Census only: exports whose calls waited at the frame gate, and scene calls made off the frame owner.
    std::map<void*,std::pair<uint64_t,uint64_t>> gate_sites,offowner_scene_sites;std::mutex offowner_sites_mutex;
    // Census (milestone 6 diagnosis): scene calls (call_scene) that waited for a recording to release or finish, and
    // the api_mutex wait in front of them; ordinary-call recording waits split by lane (the frame owner, which is the
    // build thread under the split, against every other thread).
    uint64_t scene_waits{},scene_wait_us{},scene_lock_waits{},scene_lock_us{},owner_waits{},owner_wait_us{},latch_waits{},latch_wait_us{};
    uint64_t upload_flushes{},upload_present_us{},upload_submit_us{},end_upload_calls{},end_upload_us{},end_upload_slow{},end_upload_in_flight{},end_upload_in_flight_us{};
    // Census: recording waits in call() by the waiting thread's OS description (.NET publishes Thread.Name there, so
    // the build thread reads "Vulkan frame build"), independent of which thread last began a frame.
    std::map<std::string,std::pair<uint64_t,uint64_t>> wait_threads;
    static const std::string& thread_label(){
        thread_local std::string label=[]{std::string name;
#if defined(_WIN32)
            PWSTR description=nullptr;if(SUCCEEDED(GetThreadDescription(GetCurrentThread(),&description))&&description){for(PWSTR c=description;*c;++c)name.push_back(*c<128?char(*c):'?');LocalFree(description);}
#endif
            if(name.empty()){std::ostringstream id;id<<"thread "<<std::this_thread::get_id();name=id.str();}return name;}();
        return label;}
    std::map<void*,std::pair<uint64_t,uint64_t>> scene_wait_sites;
    // The thread that builds frames (scene_owner persists; frame_owner clears when each frame ends).
    bool on_frame_owner()const{auto owner=scene_owner.load(std::memory_order_relaxed);return owner!=std::thread::id{}&&owner==std::this_thread::get_id();}
    // Scene-mutating calls (call_scene, call_deferrable_scene) belong to the thread that builds frames; under the frame
    // split, Apply issues none (its native scene work moved to Build's prologue). Counted always; with
    // SE_VULKAN_SCENE_CALL_ASSERT=1 the first offender per export is printed to stderr. Pending: a pass frame or
    // recording was in flight, where an interleaved call would reorder the deferred queue.
    bool scene_call_assert=env_flag("SE_VULKAN_SCENE_CALL_ASSERT",false);
    std::atomic<std::thread::id> scene_owner{};std::atomic<uint64_t> offowner_scene_calls{},offowner_scene_pending{};
    void check_scene_caller(const char* where){
        std::thread::id owner=scene_owner.load(std::memory_order_relaxed);
        if(owner==std::thread::id{}||owner==std::this_thread::get_id())return;
        bool pending;{std::lock_guard q(deferred_mutex);pending=record_in_flight;}pending=pending||recording;
        ++offowner_scene_calls;if(pending)++offowner_scene_pending;
#if defined(_WIN32)
        if(pipeline_census){void* frames[4]{};CaptureStackBackTrace(0,4,frames,nullptr);std::lock_guard sites(offowner_sites_mutex);for(void* frame:frames){auto& site=offowner_scene_sites[frame];++site.first;site.second+=pending?1:0;}}
#endif
        if(scene_call_assert&&offowner_scene_calls.load()==1)std::fprintf(stderr,"SE_VULKAN_SCENE_CALL_ASSERT: scene call %s from a thread other than the frame owner (pending=%d)\n",where,int(pending));
    }
    std::mutex snapshot_mutex;ReadSnapshot snapshot;std::atomic<bool> snapshot_published{};uint64_t pipelined_frames{},pipelined_mask_mismatches{},pipelined_waits{},pipelined_wait_us{};
    // Wait census (only with SE_VULKAN_PIPELINE_REPORT): native frame address -> waits, microseconds.
    bool pipeline_census=std::getenv("SE_VULKAN_PIPELINE_REPORT")!=nullptr;std::map<void*,std::pair<uint64_t,uint64_t>> pipelined_wait_sites;
    // Census only: ordinary calls by return frame: calls, us, us while an async present was in flight.
    std::map<void*,std::array<uint64_t,3>> call_sites;std::map<void*,std::array<uint64_t,4>> gap_sites,gap_waited_sites;
    // Phase census (Plan 3 milestone 3, with SE_VULKAN_PIPELINE_REPORT): every native call, keyed by the calling
    // thread's census phase (sevk_set_census_phase; 0 = untagged, not counted), to list what each build stage calls.
    static inline thread_local uint32_t tl_census_phase=0;std::mutex phase_sites_mutex;std::map<std::pair<void*,uint32_t>,uint64_t> phase_sites;
    void note_phase_call(){
#if defined(_WIN32)
        if(!pipeline_census||!tl_census_phase)return;void* frames[5]{};USHORT n=CaptureStackBackTrace(1,5,frames,nullptr);
        std::lock_guard lock(phase_sites_mutex);for(USHORT i=0;i<n;++i)++phase_sites[{frames[i],tl_census_phase}];
#endif
    }
    // Census only: time ordinary calls spent acquiring api_mutex (held by recording for all of end_frame), by return frame.
    std::map<void*,std::array<uint64_t,2>> lock_sites;uint64_t lock_wait_us{};
    // Census only: launch->record task end, and launch->lock request for blocked calls (waits over 20 us).
    uint64_t tl_record_end_us{},tl_record_ends{},lock_request_since_launch_us{},lock_blocked{};
    // Census only: after submit -> present started, generated frame, frame generation, end_frame return, record task end.
    uint64_t tl_post_us[5]{};
    // Census of the recording's start and end: launch to stage entry, api_mutex hand-over, settle_cells, the early
    // release, and the end-of-recording re-lock of api_mutex (held meanwhile by the next frame's scene calls).
    uint64_t launch_lap_us[5]{};
    std::atomic<bool> relock_wanted{false};std::chrono::steady_clock::time_point tl_post_at{};
    void tl_post(int i){auto now=std::chrono::steady_clock::now();tl_post_us[i]+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(now-tl_post_at).count());tl_post_at=now;}
    std::map<void*,std::pair<uint64_t,uint64_t>> packing_wait_sites;uint64_t packing_blocked[2]{},packing_blocked_us[2]{};
    VkSurfaceKHR surface{}; VkSwapchainKHR swapchain{};
    sevk_reflex::Session reflex;
    sevk_reflex::SubmissionAttribution reflex_submissions;
    sevk_reflex::Output reflex_frame{};
    bool reflex_deferred_primary{};
    sevk_reflex::Output reflex_normalize(sevk_reflex::Output output) const {
        if(!output.parent)return {};
        auto state=reflex.state();
        return state.bound&&state.epoch==output.epoch&&state.configured_mode!=UINT32_MAX?output:sevk_reflex::Output{};
    }
    sevk_reflex::Output reflex_output() const {return reflex_normalize(sevk_reflex::output_for(this));}
    template<class Fn> auto capture_reflex(Fn fn) {
        auto output=reflex_output();
        return [output,fn=std::move(fn)](Renderer& r)mutable{sevk_reflex::OutputScope scope(&r,output);return fn(r);};
    }
    VkResult reflex_submit(VkQueue target,VkSubmitInfo2 info,sevk_reflex::Output output,const char* kind="direct") {
        auto state=reflex.state();
        uint64_t parent=state.bound&&state.epoch==output.epoch&&state.configured_mode!=UINT32_MAX?output.parent:0;
        if(parent&&env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex submit: kind=%s queue=%p parent=%llu ordinal=%llu epoch=%llu thread=%zu\n",kind,reinterpret_cast<void*>(target),(unsigned long long)parent,(unsigned long long)output.ordinal,(unsigned long long)output.epoch,std::hash<std::thread::id>{}(std::this_thread::get_id()));
        if(target==queue)wait_paced_submit(); // timeline values must reach the queue in order
        std::unique_lock exclusive(queue_mutex,std::defer_lock);if(target==queue)exclusive.lock();
        return reflex_submissions.submit(target,info,parent,[&](const VkSubmitInfo2& tagged){return vkQueueSubmit2(target,1,&tagged,VK_NULL_HANDLE);});
    }
    VkResult reflex_present(VkQueue target,const VkPresentInfoKHR& info,sevk_reflex::Output output) {
        auto state=reflex.state();
        bool tracked=output.parent&&state.bound&&state.epoch==output.epoch&&state.configured_mode!=UINT32_MAX;
        if(tracked)reflex.mark(output.parent,output.ordinal?10:4,output.epoch);
        if(tracked&&env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex present: queue=%p parent=%llu ordinal=%llu epoch=%llu thread=%zu\n",reinterpret_cast<void*>(target),(unsigned long long)output.parent,(unsigned long long)output.ordinal,(unsigned long long)output.epoch,std::hash<std::thread::id>{}(std::this_thread::get_id()));
        VkResult result;{std::unique_lock exclusive(queue_mutex,std::defer_lock);if(target==queue)exclusive.lock();result=reflex.host_call([&]{return vkQueuePresentKHR(target,&info);});}
        if(tracked)reflex.mark(output.parent,output.ordinal?11:5,output.epoch);
        return result;
    }
    bool reflex_extension{};bool memory_budget_extension{};
    uint32_t reflex_version{};
    VkPresentModeKHR actual_present_mode=VK_PRESENT_MODE_FIFO_KHR;uint32_t swapchain_generation{};
    bool exclusive_extension{}, exclusive_requested{}, exclusive_swapchain{}, exclusive_held{}, exclusive_denied{}; void* exclusive_monitor{};
    // Recovery state. A lost exclusive mode stays lost with the driver until it is released, so marking it
    // unheld alone made every later acquire fail and skip its frame; the screen froze on the last image.
    // exclusive_lost: a present reported the loss and the next begin_frame releases it.
    // exclusive_released: released after a loss with no successful present since; a second loss falls back.
    // exclusive_fallback: rebuild without the exclusive chain until sevk_set_exclusive_fullscreen asks again.
    // exclusive_extent_moves: consecutive builds whose acquisition moved the surface extent.
    bool exclusive_lost{}, exclusive_released{}, exclusive_fallback{}; uint32_t exclusive_extent_moves{};
    VkFormat color_format{ VK_FORMAT_R8G8B8A8_SRGB }; VkExtent2D extent{}, output_extent{}, present_extent{}; uint32_t sprite_w{}, sprite_h{};
    std::vector<VkImage> swap_images; std::vector<VkImageView> swap_views;
    std::vector<VkSemaphore> present_semaphores; std::vector<bool> image_initialized;
    struct PresentResult {VkResult result;uint64_t begin_ns,end_ns,wait_begin_ns{};VkResult generated=VK_RESULT_MAX_ENUM;};
    // Async present runs on its own stage thread; present_pending marks an unjoined result.
    sevk_jobs::Stage present_stage;PresentResult present_result{};bool present_pending{};
    // Decoupled present (SE_VULKAN_DECOUPLED_PRESENT=0 turns it off; C1). vkQueuePresentKHR holds its queue for about
    // 1.2 ms here, and the recording had to join the previous present before acquiring the swapchain image and before
    // submitting, about 0.45 ms of wait a frame. In this mode the frame composes into a per-slot output image and
    // never touches the swapchain or the present queue: a worker acquires, copies the output in on a second queue of
    // the same family, and presents, in order, up to two frames behind. Frame generation keeps the direct path.
    // Default off since 2026-12-09: on driver 621.01 (Vulkan 1.4.357) the worker's vkQueuePresentKHR blocks about
    // 15 ms and the render thread inherits it through the two-task queue (Pertam hidden lane: cadence 15.8 ms on,
    // 6.75 ms off; present call 15.1 ms on, 0.36 ms off). SE_VULKAN_DECOUPLED_PRESENT=1 restores it for testing.
    bool decoupled_present_enabled=env_flag("SE_VULKAN_DECOUPLED_PRESENT",false),frame_decoupled{};VkQueue present_queue{};uint32_t queue_family_queues{},present_family{UINT32_MAX};bool present_family_split=env_flag("SE_VULKAN_PRESENT_FAMILY",true);
    bool present_cross_family()const{return present_queue&&present_family!=UINT32_MAX&&present_family!=queue_family;}
    struct DecoupledPresent{Image output[2];bool initialized[2]{};VkExtent2D size{};VkCommandPool pool{};std::vector<VkCommandBuffer> commands;std::vector<uint64_t> command_done;
        std::vector<VkSemaphore> acquire;uint32_t ring{};VkSemaphore timeline{};uint64_t value{},slot_value[2]{};
        std::thread thread;std::mutex mutex;std::condition_variable cv;std::deque<std::function<PresentResult()>> tasks;std::vector<PresentResult> results;bool busy{},stopping{};} decoupled;
    // Hang diagnostics (SE_VULKAN_PRESENT_WATCHDOG=1; C1): the worker's stage, and a watchdog that appends the present and
    // timeline state to %TEMP%\sevk-present-hang.txt when frames stop for 5 s. It found the cross-queue deadlock.
    std::atomic<int> decoupled_stage{0};std::atomic<uint64_t> worker_ns[6]{};std::atomic<uint64_t> worker_tasks{};std::atomic<uint64_t> decoupled_copied{0};
    // Present gate (SE_VULKAN_PRESENT_GATE=1, off; C1): the present call holds a driver-wide lock for about 1.3 ms and
    // stalls queue submits on other threads, so this delays a pipelined frame's present until Build launched the
    // recording two frames on. Measured worse (6.1 ms against 4.9): the present then waits behind the next frame's GPU
    // work (3.9 ms calls) and the GPU frame grows to 3.7 ms. Kept as a diagnostic.
    std::atomic<uint64_t> launches{0};bool present_gate=env_flag("SE_VULKAN_PRESENT_GATE",false);std::atomic<bool> gate_flush{false};std::mutex gate_mutex;std::condition_variable gate_cv;
    void wait_present_gate(uint64_t target){if(!target)return;std::unique_lock lock(gate_mutex);gate_cv.wait_for(lock,std::chrono::milliseconds(50),[&]{return gate_flush.load()||launches.load()>=target;});}
    void open_present_gate(){gate_flush=true;{std::lock_guard lock(gate_mutex);}gate_cv.notify_all();}std::thread present_watchdog;std::atomic<bool> watchdog_stop{false};std::atomic<int> render_wait_stage{0};
    void start_present_watchdog(){static const bool enabled=env_flag("SE_VULKAN_PRESENT_WATCHDOG",false);if(!enabled||present_watchdog.joinable())return;present_watchdog=std::thread([this]{uint64_t last=~0ull;int still=0;
        while(!watchdog_stop.load()){std::this_thread::sleep_for(std::chrono::milliseconds(500));uint64_t now=stats.submitted_frames;if(now!=last){last=now;still=0;continue;}if(++still!=10)continue;
            uint64_t main_done=0,copy_done=0;if(device&&timeline)vkGetSemaphoreCounterValue(device,timeline,&main_done);if(device&&decoupled.timeline)vkGetSemaphoreCounterValue(device,decoupled.timeline,&copy_done);
            char path[512];const char* temp=std::getenv("TEMP");std::snprintf(path,sizeof(path),"%s\\sevk-present-hang.txt",temp?temp:".");
            if(FILE* f=std::fopen(path,"a")){std::fprintf(f,"stuck frames=%llu stage=%d render_wait=%d decoupled=%d tasks=%zu busy=%d value=%llu slot=%llu,%llu main_next=%llu main_done=%llu copy_done=%llu slot_completion=%llu,%llu present_calls=%llu recording=%d\n",
                (unsigned long long)now,decoupled_stage.load(),render_wait_stage.load(),frame_decoupled?1:0,decoupled.tasks.size(),decoupled.busy?1:0,(unsigned long long)decoupled.value,(unsigned long long)decoupled.slot_value[0],(unsigned long long)decoupled.slot_value[1],
                (unsigned long long)next_completion,(unsigned long long)main_done,(unsigned long long)copy_done,(unsigned long long)slots[0].completion,(unsigned long long)slots[1].completion,(unsigned long long)present_flow.completed_calls,recording?1:0);std::fclose(f);}}});}
    void decoupled_worker(){std::unique_lock lock(decoupled.mutex);
        for(;;){decoupled.cv.wait(lock,[&]{return decoupled.stopping||!decoupled.tasks.empty();});if(decoupled.tasks.empty())return;
            auto task=std::move(decoupled.tasks.front());decoupled.tasks.pop_front();decoupled.busy=true;lock.unlock();
            PresentResult result{VK_ERROR_DEVICE_LOST,0,0};try{result=task();}catch(...){}
            lock.lock();decoupled.busy=false;decoupled.results.push_back(result);decoupled.cv.notify_all();}}
    // Asynchronous frame-queue submission (SE_VULKAN_ASYNC_SUBMIT=1, opt-in, C1). With the decoupled present the
    // frame queue carries only the frame and upload-batch submits; one FIFO thread issues them in timeline order, so
    // the recording thread no longer blocks (about 0.2 ms) behind the present call's driver lock. Measured neutral
    // (batches 84-85: 4.72 against 4.73 ms): the build thread then paces the frame. Every other frame-queue user
    // drains the FIFO first (join_present). A failed submit is raised at the next frame.
    bool async_submit_enabled=env_flag("SE_VULKAN_ASYNC_SUBMIT",false);
    struct SubmitFifo{std::thread thread;std::mutex mutex;std::condition_variable cv;std::deque<std::function<void()>> tasks;bool busy{},stopping{};} submit_fifo;
    std::atomic<int32_t> submit_error{0};
    std::atomic<uint64_t> accepted_async_frames{0};
    uint64_t accepted_direct_frames{};
    bool async_submit_active()const{return async_submit_enabled&&frame_decoupled;}
    void fail_submit(VkResult result){
        // All remaining tasks are later in timeline order. Submitting one could put
        // a wait for a cancelled upload on the GPU, which even device idle cannot drain.
        {std::lock_guard lock(submit_fifo.mutex);if(!submit_error.load()){
            if(result==VK_ERROR_DEVICE_LOST)device_lost=true;
            submit_error.store(result);
        }submit_fifo.tasks.clear();}
        open_present_gate();submit_fifo.cv.notify_all();record_cv.notify_all();
    }
    void submit_worker(){std::unique_lock lock(submit_fifo.mutex);
        for(;;){submit_fifo.cv.wait(lock,[&]{return submit_fifo.stopping||!submit_fifo.tasks.empty();});if(submit_fifo.tasks.empty())return;
            auto task=std::move(submit_fifo.tasks.front());submit_fifo.tasks.pop_front();submit_fifo.busy=true;lock.unlock();
            try{task();}catch(...){fail_submit(VK_ERROR_UNKNOWN);}
            lock.lock();submit_fifo.busy=false;submit_fifo.cv.notify_all();}}
    void submit_async(std::function<void()> task){
        if(!submit_fifo.thread.joinable()){submit_fifo.stopping=false;submit_fifo.thread=std::thread([this]{
#if defined(_WIN32)
            SetThreadDescription(GetCurrentThread(),L"Vulkan frame submit");
#endif
            submit_worker();});}
        descriptor_batch::flush();{std::lock_guard lock(submit_fifo.mutex);raise_submit_error();submit_fifo.tasks.push_back(std::move(task));}submit_fifo.cv.notify_all();}
    void raise_submit_error()const{
        int32_t error=submit_error.load();
        if(error==VK_ERROR_DEVICE_LOST)throw std::runtime_error("asynchronous frame-queue submit failed (VkResult -4, device lost)");
        if(error)check(VkResult(error),"asynchronous frame-queue submit");
    }
    bool report_submit_error()const{
        if(!async_submit_enabled||!submit_error.load())return false;
        try{raise_submit_error();}catch(const std::exception& e){global_error=e.what();}
        return true;
    }
    void drain_submits(){if(!submit_fifo.thread.joinable())return;std::unique_lock lock(submit_fifo.mutex);submit_fifo.cv.wait(lock,[&]{return submit_fifo.tasks.empty()&&!submit_fifo.busy;});}
    void stop_submits(){if(!submit_fifo.thread.joinable())return;{std::lock_guard lock(submit_fifo.mutex);submit_fifo.stopping=true;}submit_fifo.cv.notify_all();submit_fifo.thread.join();submit_fifo.tasks.clear();}
    // Queues a frame-queue submit whose infos are copied; then (optionally) the decoupled present task, so the copy is
    // never submitted before the frame it waits for.
    void submit_frame_async(VkCommandBuffer command,std::vector<VkSemaphoreSubmitInfo> waits,std::vector<VkSemaphoreSubmitInfo> signals,std::function<PresentResult()> present,bool is_frame){
        auto output=sevk_reflex::output_for(this);
        submit_async([this,command,waits=std::move(waits),signals=std::move(signals),present=std::move(present),is_frame,output]()mutable{
            VkCommandBufferSubmitInfo info{VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO};info.commandBuffer=command;
            VkSubmitInfo2 submit{VK_STRUCTURE_TYPE_SUBMIT_INFO_2};submit.commandBufferInfoCount=1;submit.pCommandBufferInfos=&info;
            submit.waitSemaphoreInfoCount=uint32_t(waits.size());submit.pWaitSemaphoreInfos=waits.data();submit.signalSemaphoreInfoCount=uint32_t(signals.size());submit.pSignalSemaphoreInfos=signals.data();
            VkResult result=reflex_submit(queue,submit,output,"fifo");if(result!=VK_SUCCESS){fail_submit(result);return;}
            if(is_frame)++accepted_async_frames;
            if(present)enqueue_decoupled(std::move(present));});}
    void enqueue_decoupled(std::function<PresentResult()> task){
        if(!decoupled.thread.joinable()){decoupled.stopping=false;decoupled.thread=std::thread([this]{decoupled_worker();});sevk_jobs::place_thread(decoupled.thread,"SE_VULKAN_PRESENT_CPU",default_thread_cpu(4));start_present_watchdog();}
        descriptor_batch::flush();render_wait_stage=2;std::unique_lock lock(decoupled.mutex);decoupled.cv.wait(lock,[&]{return decoupled.tasks.size()<2;});render_wait_stage=0;decoupled.tasks.push_back(std::move(task));decoupled.cv.notify_all();}
    // Applies finished presents on the calling (frame) thread; all=true waits for every queued one first.
    void drain_decoupled(bool all,bool propagate=true){std::vector<PresentResult> done;
        if(all)open_present_gate();render_wait_stage=1;{std::unique_lock lock(decoupled.mutex);if(all)decoupled.cv.wait(lock,[&]{return decoupled.tasks.empty()&&!decoupled.busy;});done.swap(decoupled.results);}render_wait_stage=0;if(all)gate_flush=false;
        for(auto& r:done)accept_present(r,propagate);}
    void stop_decoupled(){open_present_gate();watchdog_stop=true;if(present_watchdog.joinable())present_watchdog.join();if(!decoupled.thread.joinable())return;{std::lock_guard lock(decoupled.mutex);decoupled.stopping=true;}decoupled.cv.notify_all();decoupled.thread.join();decoupled.results.clear();}
    void wait_timeline(VkSemaphore semaphore,uint64_t value,const char* operation){
        VkSemaphoreWaitInfo w{VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO};w.semaphoreCount=1;w.pSemaphores=&semaphore;w.pValues=&value;
        // A reservation may never reach the GPU. Normal waits complete directly
        // in the first call and do not synchronize the recording and submit threads.
        VkResult result;
        do{if(async_submit_enabled)raise_submit_error();result=vkWaitSemaphores(device,&w,async_submit_enabled?20000000ull:UINT64_MAX);}while(result==VK_TIMEOUT);
        check_gpu(result,operation);
    }
    void wait_decoupled_copies(){if(decoupled.timeline&&decoupled.value)wait_timeline(decoupled.timeline,decoupled.value,"wait for decoupled copies");}
    // Frame generation (bit 2) presents its own extra frame; low latency (bit 64, DX11 MaximumFrameLatency 1) cannot
    // leave up to two copy-and-present tasks queued on the worker. Both present directly.
    bool decoupled_ready()const{return decoupled_present_enabled&&swapchain&&present_queue&&swap_transfer&&async_present&&decoupled.output[0].handle&&!(display_flags&(2|64));}
    bool async_present=!std::getenv("SE_VULKAN_ASYNC_PRESENT") || std::strcmp(std::getenv("SE_VULKAN_ASYNC_PRESENT"),"0")!=0;
    // Present overlap (SE_VULKAN_PRESENT_OVERLAP=0 turns it off): the direct async present of frame N waits for N's
    // GPU work, then presents. The recording of N+1 joined that task before acquiring its image and before submitting,
    // so it waited for N's GPU work and the GPU then idled through the rest of the recording and the submit (planet
    // hold: about 0.23 ms of join a frame, GPU 1.42 ms against a 1.91 ms frame). In this mode queue_mutex makes the
    // frame queue's submits and presents and the swapchain's acquires exclusive instead. Mode 1 (default): N+1 acquires
    // its image while N's present waits and joins it only before submitting, so the recording after the acquire
    // overlaps N's GPU work. Mode 2 also submits N+1 before N's present and joins where N+1's present is queued;
    // synchronization validation then reports WRITE_AFTER_PRESENT on the swapchain images (the present still waits
    // on N's own semaphore chain), so it stays opt-in. A second spare swapchain image lets N+1 hold its image while
    // N's is still unpresented. Direct present only: decoupled present (off by default; asynchronous submission
    // acts only with it) keeps the join. SE_VULKAN_PRESENT_OVERLAP=0 joins before acquiring, as before.
    uint32_t present_overlap_mode=[]{auto v=std::getenv("SE_VULKAN_PRESENT_OVERLAP");return v?uint32_t(std::strtoul(v,nullptr,10)):1u;}();bool present_overlap=present_overlap_mode!=0;uint32_t swap_spare_images{};std::mutex queue_mutex;uint64_t overlap_frames{};
    bool overlap_present()const{return present_overlap&&async_present&&!frame_decoupled&&!decoupled_present_enabled&&swap_spare_images>=2&&!submit_fifo.thread.joinable()&&!decoupled.thread.joinable();}
    // Deferred acquire (SE_VULKAN_DEFERRED_ACQUIRE=0 restores acquiring in begin_frame): the swapchain image
    // is acquired at the start of end_frame, so begin_frame no longer joins the previous async present
    // (vkQueuePresentKHR blocks for milliseconds) on the render thread. Acquire and present share the
    // swapchain's host synchronization, so the join moves with the acquire. A frame whose deferred
    // acquire fails (out of date, exclusive mode lost) is submitted without its swapchain pass and
    // without presenting; the next begin_frame recreates the swapchain.
    bool deferred_acquire=!std::getenv("SE_VULKAN_DEFERRED_ACQUIRE") || std::strcmp(std::getenv("SE_VULKAN_DEFERRED_ACQUIRE"),"0")!=0;
    bool target_ready=true;
    // Early release (default; SE_VULKAN_EARLY_RELEASE=0 turns it off): once a pipelined recording has snapshotted the render-thread
    // scene state it reads (pinned world submission, pass groups and streams, pass flags, probe plan), it
    // releases api_mutex, and scene calls (call_scene) for the next frame proceed while it records.
    static inline thread_local bool tl_recording_thread=false;
    bool early_release=env_flag("SE_VULKAN_EARLY_RELEASE",true);
    // Spot caster grid (spots.inc); SE_VULKAN_SPOT_GRID=0 turns it off.
    bool spot_grid=env_flag("SE_VULKAN_SPOT_GRID",true);
    // Spot lighting passes run the stock spot shader as a full-screen triangle; scissor each to its projected cone (C2).
    bool spot_scissor_enabled=env_flag("SE_VULKAN_SPOT_SCISSOR",true);uint64_t spot_scissor_pixels{},spot_full_pixels{};
    bool pass_material_reuse=env_flag("SE_VULKAN_PASS_MATERIAL_REUSE",false);
    bool parallel_prepare=env_flag("SE_VULKAN_PARALLEL_PREPARE",true);
    // SE_VULKAN_PASS_STREAM_PARALLEL_KB: the stream copy goes to the pool from this size (default 2048 KB).
    uint64_t pass_stream_parallel_bytes=[]{const char* v=std::getenv("SE_VULKAN_PASS_STREAM_PARALLEL_KB");return (v?std::strtoull(v,nullptr,10):2048ull)*1024;}();uint64_t world_mesh_revision{},pass_mesh_checked_revision{UINT64_MAX};
    bool parallel_main=env_flag("SE_VULKAN_PARALLEL_MAIN",true);
    std::atomic<bool> record_released{false};std::unique_lock<std::mutex>* record_lock{};std::unique_lock<std::mutex>* scene_lock{};
    uint64_t early_releases{};
    struct RecordingView {bool valid{};std::vector<native_pass::Group> groups;std::vector<std::shared_ptr<native_pass::InstanceStream>> streams;bool pass_ready{};std::array<uint32_t,64> spot_views{};uint64_t static_dirty{};} rec_view;
    // The recording view often holds the last references to about 3,000 replaced instance streams; freeing them cost
    // the recording thread about 0.25 ms a frame (C1). They are swapped out and released on a worker instead.
    std::vector<native_pass::Group> retired_groups;std::vector<std::shared_ptr<native_pass::InstanceStream>> retired_streams;sevk_jobs::Group retire_job;
    void retire_recording_view(){retire_job.join();retired_groups.swap(rec_view.groups);retired_streams.swap(rec_view.streams);
        if(retired_groups.empty()&&retired_streams.empty())return;
        sevk_jobs::shared().submit(retire_job,sevk_jobs::Upload,sevk_jobs::Priority::Normal,[this]{retired_groups.clear();retired_streams.clear();});}
    uint64_t spot_managed_static{},spot_fade_static{};
    VkCommandPool csm_pools[2]{};VkCommandBuffer csm_commands[2]{};sevk_jobs::Group csm_job;bool csm_copy_pending{},csm_alias{};
    // Recording and its job workers read the snapshot; scene calls (WorldState::tl_scene_side) read live state.
    bool rec_view_active()const{return rec_view.valid&&!WorldState::tl_scene_side;}
    // True inside a scene call made while an early-released recording runs.
    bool overlap_from_caller()const{return WorldState::tl_scene_side&&record_released.load(std::memory_order_acquire);}
    // A frame is open on the caller: during overlap, the recording thread's frame is not the caller's.
    bool frame_open()const{return overlap_from_caller()?false:recording;}
    const std::vector<native_pass::Group>& pass_groups(){return rec_view_active()?rec_view.groups:pass_scene.scene.render_groups();}
    const std::vector<std::shared_ptr<native_pass::InstanceStream>>& pass_streams(){return rec_view_active()?rec_view.streams:pass_scene.scene.instance_streams();}
    // pass_over_capacity: this frame's native pass streams passed the device bound (prepare_pass_gpu), so its groups
    // draw nowhere this frame rather than fail it.
    bool pass_ready_now()const{return !pass_over_capacity.load(std::memory_order_relaxed)&&(rec_view_active()?rec_view.pass_ready:pass_scene.ready);}
    uint32_t pass_spot_view(uint32_t light)const{return rec_view_active()?rec_view.spot_views[light]:pass_scene.spot_views[light];}
    uint64_t pass_static_dirty()const{return rec_view_active()?rec_view.static_dirty:pass_scene.static_dirty;}
    // Plan 4: the caller itself has a frame open. Build's GPU-scene writes are fine while another thread holds a
    // latched frame open (stage B) or a released recording runs; they touch only pending inputs and host rows.
    // GPU-scene waits on record_cv, reporting their state to stderr every 2 s they last (hang diagnosis).
    template<class Ready> void gpu_scene_wait(const char* what,Ready ready){
        if(async_submit_enabled){wait_record(*scene_lock,ready);return;}
        while(!record_cv.wait_for(*scene_lock,std::chrono::seconds(2),ready)){std::fprintf(stderr,"GPU-scene %s wait: next_ready=%d recording=%d owner_is_me=%d pending=%d running=%d released=%d build_stages=%d\n",what,
            int(opaque_reference.next_ready),int(recording),int(frame_owner==std::this_thread::get_id()),int(record_pending),int(record_running),int(record_released.load()),int(build_stages));std::fflush(stderr);}}
    uint64_t gpu_frames_missed{},gpu_frames_applied{},gpu_frames_latched{};
    bool own_frame_open()const{return recording&&frame_owner==std::this_thread::get_id()&&!overlap_from_caller();}
    // A scene call that replaces tables an open, pending or recording frame uses (GPU-scene rebind or publication,
    // rare): wait until there is none. Frame-closing calls notify record_cv while gate_waiters is set.
    void wait_scene_idle(){if(!scene_lock)return;++gate_waiters;struct Leave{uint32_t& n;~Leave(){--n;}} leave{gate_waiters};
        gpu_scene_wait("idle",[&]{return !record_pending&&!record_running&&!opaque_reference.latch_unbegun&&!(recording&&frame_owner!=std::this_thread::get_id());});
        if(record_failed){record_failed=false;throw std::runtime_error(record_error);}flush_deferred();}
    // A scene call that needs the full recording to finish first (rare paths).
    void wait_for_recording_end(){if(!overlap_from_caller()||!scene_lock)return;wait_record(*scene_lock,[&]{return !record_running;});if(record_failed){record_failed=false;throw std::runtime_error(record_error);}flush_deferred();}
    // Plan 3 milestone 5 (build stages): the pass snapshot a recording uses is taken when its world is queued, per
    // submission, because the next frame's stage A clears, prepares and commits the pass scene before this recording
    // starts. Off, the recording snapshots the live pass scene when it releases the lock, as before.
    bool build_stages{};std::array<RecordingView,2> queued_views;
    void capture_queued_view(){
        if(!build_stages)return;latch_opaque_reference_queued(world.active_submission);auto& view=queued_views[world.active_submission];
        view.groups=pass_scene.scene.render_groups();view.streams=pass_scene.scene.instance_streams();view.pass_ready=pass_scene.ready;
        view.spot_views=pass_scene.spot_views;view.static_dirty=pass_scene.static_dirty;pass_scene.static_dirty=0;view.valid=true;}
    // Recording thread, after settle_cells: snapshot, plan probes, release api_mutex.
    void release_recording_lock(){
        if(!early_release||!tl_recording_thread||!record_lock||!record_lock->owns_lock()||pending_world.active)return;
        auto& queued=queued_views[uint32_t(std::max(world.recording_submission,0))&1u];
        if(build_stages&&queued.valid){rec_view.groups.swap(queued.groups);rec_view.streams.swap(queued.streams);rec_view.pass_ready=queued.pass_ready;
            rec_view.spot_views=queued.spot_views;rec_view.static_dirty=queued.static_dirty;queued.valid=false;queued.groups.clear();queued.streams.clear();}
        else{rec_view.groups=pass_scene.scene.render_groups();rec_view.streams=pass_scene.scene.instance_streams();rec_view.pass_ready=pass_scene.ready;
        rec_view.spot_views=pass_scene.spot_views;rec_view.static_dirty=pass_scene.static_dirty;pass_scene.static_dirty=0;}
        rec_view.valid=true;
        if(!probe_planned)plan_probes();++early_releases;
        record_released.store(true,std::memory_order_release);record_lock->unlock();record_cv.notify_all();
    }
    // Lazy deferred acquire: end_frame acquires only before the first use of the swapchain image (the AfterUpscale
    // guest stage and swapchain pass, or a guest reading the display image earlier), so recording does not start
    // by waiting for the previous present to finish.
    bool frame_image_pending{};
    bool ensure_frame_image(){if(!frame_image_pending)return target_ready;frame_image_pending=false;auto acquire_at=std::chrono::steady_clock::now();
        cpu_lap("join present");if(paced_presents()){const uint64_t begin=present_clock();wait_paced(1);fg_note_wait(&FgLive::queue_ms,begin);}else if(!overlap_present())join_present();else{poll_present();++overlap_frames;record_count("present overlap frames",1.0);}cpu_lap("acquire");target_ready=acquire_frame_image(slots[slot_index],false)==0;cpu_lap("after acquire");
        work.acquire_us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-acquire_at).count());return target_ready;}
    bool present_after_gpu=!std::getenv("SE_VULKAN_PRESENT_AFTER_GPU") || std::strcmp(std::getenv("SE_VULKAN_PRESENT_AFTER_GPU"),"0")!=0;
    SevkPresentFlowStats present_flow{sizeof(SevkPresentFlowStats),SEVK_ABI_VERSION};
    bool capture_present_samples=std::getenv("SE_VULKAN_PRESENT_SAMPLES") && std::strcmp(std::getenv("SE_VULKAN_PRESENT_SAMPLES"),"1")==0;std::deque<SevkPresentSample> present_samples;
    static uint64_t present_clock(){return uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());}
    void accept_present(PresentResult value,bool propagate=true){
        // The generated frame's own result; the real frame below reports loss and resize for both.
        if(value.generated!=VK_RESULT_MAX_ENUM){if(value.generated==VK_SUCCESS||value.generated==VK_SUBOPTIMAL_KHR)fg_presented();else fg_present_failed("present-fail","The generated frame's present was rejected.");}
        if(capture_present_samples){present_samples.push_back({present_flow.completed_calls+1,value.end_ns,present_flow.last_completed_ns?value.end_ns-present_flow.last_completed_ns:0,value.end_ns-value.begin_ns});if(present_samples.size()>4096)present_samples.pop_front();}
        if(record_laps.enabled&&value.wait_begin_ns){record_count("present gpu wait us",double(value.begin_ns-value.wait_begin_ns)/1000.0);record_count("present call us",double(value.end_ns-value.begin_ns)/1000.0);}
        present_flow.last_call_us=uint32_t((value.end_ns-value.begin_ns)/1000);present_flow.total_call_ns+=value.end_ns-value.begin_ns;
        if(present_flow.last_completed_ns)present_flow.total_interval_ns+=value.end_ns-present_flow.last_completed_ns;
        present_flow.last_completed_ns=value.end_ns;present_flow.completed_calls++;present_flow.result=uint32_t(value.result);
        if(value.result==VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT){exclusive_held=false;exclusive_lost=true;return;}
        if(value.result==VK_SUCCESS||value.result==VK_SUBOPTIMAL_KHR)exclusive_released=false;
        if(value.result==VK_ERROR_OUT_OF_DATE_KHR){surface_dirty=true;return;}
        if(value.result==VK_SUBOPTIMAL_KHR)surface_poll_due=true;
        else if(value.result!=VK_SUCCESS && value.result!=VK_SUBOPTIMAL_KHR && propagate)check_gpu(value.result,"present rendered frame");
        if(value.result==VK_SUCCESS||value.result==VK_SUBOPTIMAL_KHR)++stats.presented_frames;
    }
    void join_present(bool propagate=true,bool propagate_submit=true){
        critical_profile::Scope critical_join(critical_profile::PresentJoin);
        // Queued frame submits enqueue their presents: drain them first.
        if(submit_fifo.thread.joinable()){open_present_gate();drain_submits();}
        if(decoupled.thread.joinable())drain_decoupled(true,propagate);
        else gate_flush=false;
        wait_paced(0,propagate);
        if(propagate_submit&&async_submit_enabled)raise_submit_error();
        if(!present_pending)return;
        auto begin=present_clock();present_stage.wait();present_pending=false;auto result=present_result;present_flow.last_join_us=uint32_t((present_clock()-begin)/1000);accept_present(result,propagate);
    }
    void poll_present(){if(present_pending&&!present_stage.pending())join_present();}
    Image offscreen{}, depth{}; bool offscreen_initialized{}, depth_initialized{};
    VkDescriptorPool descriptors{}; VkDescriptorSetLayout frame_layout{}, texture_layout{}, shadow_layout{};
    VkPipelineLayout pipeline_layout{}; VkPipeline sprite_pipeline{}, additive_pipeline{}, mesh_pipeline{}, transparent_pipeline{}, mesh_additive_pipeline{};
    VkPipeline lcd_pipeline{}, lcd_additive_pipeline{}, shadow_pipeline{}, skybox_pipeline{}, mesh_additive_top_pipeline{};
    // DebugDrawLine3D replay (stock MyLinesRenderer): [0] depth-read, [1] IgnoreDepth.
    VkPipeline line_pipelines[2]{}; std::vector<SevkLineVertex> frame_lines[2]; uint64_t debug_line_vertices{};
    VkPipeline sprite_premul_pipeline{}, sprite_premul_additive_pipeline{}, lcd_premul_pipeline{}, lcd_premul_additive_pipeline{};
    std::array<Image,8> shadow_images{}; VkDescriptorSet shadow_descriptor{}; VkSampler shadow_sampler{};
    float shadow_matrices[8][16]{}, shadow_splits[8]{}, saved_shadow_matrices[8][16]{}; uint32_t shadow_count{}, saved_shadow_count{}, shadow_resolution{1024},requested_shadow_resolution{1024};float shadow_bias{.001f};bool shadow_blur_enabled{}, saved_shadows{};uint64_t saved_caster_signature{};
    bool scheduled_shadows{};uint32_t shadow_update_mask{255},shadow_valid_mask{255},shadow_image_mask{};
    std::array<uint8_t,1200> shadow_pass_constants{};bool shadow_pass_constants_provided{};
    bool shadow_depth_bias_clamp{};
    std::vector<SevkDrawMesh> frame_meshes; std::vector<SevkSprite> frame_sprites;
    VkPipelineCache pipeline_cache{}; VkSampler sampler{}, sprite_sampler{};
    uint32_t anisotropy_samples{1}; float anisotropy_limit{1}, mip_bias{};
    VkSemaphore timeline{}; VkCommandPool upload_pool{};
    std::array<Slot, 2> slots{}; uint32_t slot_index{}, image_index{}; uint64_t next_completion{};
    bool recording{}, suspended{}, surface_dirty{}, vsync{}, validation{}, readback_supported{};
    bool steam_mutable_swapchain{};
    std::atomic<bool> device_lost{};
    std::string fifo_device_fault;
    bool last_image_valid{}; uint32_t last_image_index{};
    Buffer capture{}; bool capture_requested{}, capture_valid{}; uint64_t capture_completion{};
    std::unordered_map<uint64_t, Texture> textures;
    uint64_t texture_removals{}; // raised on every texture removal: resident material validation re-runs after one
    std::unordered_map<uint64_t, Mesh> meshes;
    std::vector<Retired> retired;
    SevkGpuOpaqueCapabilities opaque_caps{sizeof(SevkGpuOpaqueCapabilities),SEVK_ABI_VERSION};
    // Largest single GPU-scene binding: the device's maxStorageBufferRange (gpu_opaque::binding_range), set at device creation.
    uint64_t opaque_range=gpu_opaque::storage_range;
    // descriptorBindingVariableDescriptorCount is enabled: the stock texture layout declares the device capacity and each
    // set is allocated with the slots its publication uses (gpu_opaque::texture_capacity).
    bool opaque_variable_textures{};
    // Pass-path world arenas (draw objects, instance streams, native pass streams, retained records, model expansion):
    // world_capacity::arena_limit of the device's maxBufferSize; world_storage_range: maxStorageBufferRange, for the
    // object buffer where voxel twins bind it whole. Both set at device creation. Docs/ResourceCaps.md.
    uint64_t world_arena_limit=world_capacity::offset_limit,world_storage_range=gpu_opaque::storage_range;
    // Recording-time content dropped past those bounds instead of failing the frame (native pass streams, cell draws).
    // Counted, never silent: SE_VULKAN_RECORD_LAPS shows "capacity drops"; the last reason is capacity_note.
    std::atomic<uint64_t> capacity_drops{0};std::string capacity_note;std::atomic<bool> pass_over_capacity{false};
    void drop_for_capacity(const char* what,uint64_t needed,uint64_t limit){++capacity_drops;
        capacity_note=std::string(what)+" past the device bound ("+std::to_string(needed)+" > "+std::to_string(limit)+")";
        if(tl_recording_thread)record_count("capacity drops",1.0);}
    OpaqueReferenceState opaque_reference;
    IndexedMotionState indexed_motion;uint64_t opaque_source_epoch{};
    // Bumped whenever GPU-scene families, parts or stock batches change (publication, append, stock registration).
    uint64_t opaque_family_epoch{};
    OpaqueStockState opaque_stock;
    GpuResidentState gpu_resident;GpuSceneCosts gpu_scene_costs;std::mutex world_descriptor_mutex;
    bool gpu_resident_deltas=[](){auto value=std::getenv("SE_VULKAN_GPU_OPAQUE_RESIDENT_DELTAS");return value&&std::strcmp(value,"1")==0;}();
    // SE_VULKAN_GPU_OPAQUE_IN_PLACE=0: every resident membership change republishes the whole topology.
    // Set by publish_gpu_scene around init when spare slots exist: OLD families get room for in-place additions.
    bool gpu_range_headroom{};
    // Visible-based reference sizing (Docs/ResourceCaps.md). A derived publication whose worst case (every part in
    // every view) passes the floor reserves twice the largest reference total the GPU has emitted instead, at least the
    // floor, and grows once a frame passes three quarters of it. A frame past capacity draws the references that fit.
    // SE_VULKAN_GPU_OPAQUE_VISIBLE_SIZING=0 always reserves the worst case. SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR (rows,
    // default 1048576) keeps worst-case sizing for every scene the old fixed ceiling held.
    bool gpu_visible_sizing=[]{auto v=std::getenv("SE_VULKAN_GPU_OPAQUE_VISIBLE_SIZING");return !(v&&std::strcmp(v,"0")==0);}();
    uint64_t gpu_reference_floor=[]{auto v=std::getenv("SE_VULKAN_GPU_OPAQUE_REFERENCE_FLOOR");return v?std::max<uint64_t>(1,std::strtoull(v,nullptr,10)):uint64_t(1)<<20;}();
    bool gpu_observed_references{};uint64_t gpu_reference_worst{},opaque_reference_grow_to{},opaque_reference_growths{}; // set by publish_gpu_scene around init
    std::atomic<uint64_t> opaque_reference_peak{},opaque_reference_last{};std::atomic<bool> opaque_reference_overflowed{};
    // Recording thread: a completed frame's whole reference total (also past capacity) and its overflow bit.
    void note_opaque_reference_total(uint32_t total,bool overflow){opaque_reference_last.store(total);uint64_t peak=opaque_reference_peak.load();
        while(total>peak&&!opaque_reference_peak.compare_exchange_weak(peak,total)){}if(overflow)opaque_reference_overflowed.store(true);}
    // SE_VULKAN_GPU_OPAQUE_RETAIN_FAMILIES=0 publishes only families that have actors at that moment.
    bool gpu_retain_families=[]{auto v=std::getenv("SE_VULKAN_GPU_OPAQUE_RETAIN_FAMILIES");return !(v&&std::strcmp(v,"0")==0);}();
    // SE_VULKAN_GPU_OPAQUE_RANGE_REPARTITION=0 republishes on a batch range overflow instead of re-cutting the arena.
    bool gpu_range_repartition=[]{auto v=std::getenv("SE_VULKAN_GPU_OPAQUE_RANGE_REPARTITION");return !(v&&std::strcmp(v,"0")==0);}();
    static uint64_t old_range_slots(uint32_t n,bool headroom){return headroom&&n?uint64_t(n)+n/4+1:n;}
    bool gpu_in_place=[](){auto value=std::getenv("SE_VULKAN_GPU_OPAQUE_IN_PLACE");return !(value&&std::strcmp(value,"0")==0);}();
    // SE_VULKAN_GPU_OPAQUE_SOURCE_REUSE=0: new instance sources only append past source_used (gpu_source_rows.h off).
    bool gpu_source_reuse=[](){auto value=std::getenv("SE_VULKAN_GPU_OPAQUE_SOURCE_REUSE");return !(value&&std::strcmp(value,"0")==0);}();
    // SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES=0: a family new to the published topology republishes it (about 110 ms on
    // Pertam's 6,350 actors) instead of joining in place.
    bool gpu_append_families=[](){auto value=std::getenv("SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES");return !(value&&std::strcmp(value,"0")==0);}();
    bool gpu_owned_inputs=[](){auto value=std::getenv("SE_VULKAN_GPU_OPAQUE_OWNED_INPUTS");return value&&std::strcmp(value,"1")==0;}();
    bool opaque_conditional{};
    SevkStats stats{}; std::string error, shader_directory, cache_directory, recent_validation, last_validation_error;
    // Point lights up to the user limit (render_limits.h; 4096, stock EXTREME, by default). Spotlight
    // slots keep their separate 64-entry mask/index contract; scene submission places spots first.
    std::vector<SevkLight> lights=std::vector<SevkLight>(render_limits::max_point_lights+64); uint32_t light_count{};
    uint32_t point_light_limit{render_limits::default_point_lights},shadowed_spot_limit{render_limits::default_shadowed_spots};
    RayState ray; SevkFrameInfo submitted_frame{};
    critical_profile::State critical;
    StockGBuffer stock;
    WorldState world;
    LightTileState light_tiles;
    PassGpuState pass_scene;
    struct CellState {old_cells::Scene scene;std::unique_ptr<native_pass::ViewJobs> jobs;SevkCellStats stats{sizeof(SevkCellStats)};} cells;
    // Resident voxel cells (voxel_cells.inc): the committed parts per cell and the frame's records.
    struct VoxelState {std::array<SevkVoxelLayout,2> layouts{};std::array<bool,2> layout_ready{};std::unordered_map<uint64_t,std::vector<SevkVoxelPart>> cells;uint32_t parts{};
        std::vector<SevkVoxelRecord> records;bool pending{};struct Item{const SevkVoxelRecord* record;uint32_t layout,object_at,recipe,generation;uint32_t resident=UINT32_MAX,bucket=0;uint8_t cascades=0;};std::vector<Item> items;struct ShadowEntry{uint32_t item,bucket,at;};std::vector<ShadowEntry> shadow_entries;struct Block{const SevkVoxelRecord* record;uint32_t layout,object_at;};std::vector<Block> blocks;SevkVoxelCellStats stats{sizeof(SevkVoxelCellStats)};std::vector<SevkVoxelPart> resolved;std::shared_ptr<std::atomic<uint64_t>> mesh_applied=std::make_shared<std::atomic<uint64_t>>(0);} voxels;
    // Recipe registration from a scene call (resident voxel commits) may run while a released recording records; the
    // recorder's only recipe write, revalidating a recipe invalidated after its frame was queued, takes this too.
    std::mutex recipe_mutex;bool count_revalidations=true;
    bool deferred_cell_emission{},cells_emit_pending{},async_cell_emission{true},cells_emit_async{};sevk_jobs::Group cells_emit_job;uint32_t cells_emit_uncounted{};
    EnvironmentState environment;
    std::array<UploadSlot,2> upload_slots{}; uint32_t upload_index{};
    bool batching_uploads{}; VkCommandBuffer batch_command{}; uint64_t upload_fence{};
    // Build stages (Plan 3 milestone 5): stage A uploads while stage B closes the batch, so an upload outside a batch
    // opens one (stage B's next EndUploads submits it) and BeginUploads inside one is a no-op.
    // Cold GPU-scene publication allocates its own buffers after checking that no batch is open; it suppresses the
    // lazy batch so those allocations upload immediately, as they do on one build thread.
    bool lazy_batch_suppressed{};
    bool lazy_batch_open()const{return build_stages&&!batching_uploads&&!recording&&!lazy_batch_suppressed;}
    struct GpuMark { const char* name; uint64_t value; };
    std::array<GpuMark,8192> gpu_marks{}; uint32_t gpu_mark_head{}; bool gpu_checkpoints{}, gpu_fault{};
    void gpu_mark(VkCommandBuffer cmd,const char* name,uint64_t value){if(!gpu_checkpoints || !cmd)return;auto& m=gpu_marks[gpu_mark_head++%gpu_marks.size()];m={name,value};vkCmdSetCheckpointNV(cmd,&m);}
    bool profile_markers{}, profile_label_open{};
    // SE_VULKAN_GPU_PASS_TIMING=<file>: a timestamp at every frame mark. A completed slot adds each
    // interval to the next mark under the earlier mark's name; overlapping GPU work makes the split
    // approximate, but the intervals always sum to the frame. Written as JSON at shutdown.
    bool pipeline_statistics{};
    struct GpuPassTiming{static constexpr uint32_t capacity=96;VkQueryPool pool{};std::string path;
        std::array<std::array<const char*,capacity>,2> names{};std::array<uint32_t,2> used{};std::array<bool,2> armed{};std::array<uint64_t,2> target{};
        std::vector<std::pair<std::string,std::pair<double,uint64_t>>> passes;uint64_t frames{};double frame_ms{};
        // Pipeline statistics over the main G-buffer geometry (pass timing runs on devices with pipelineStatisticsQuery).
        VkQueryPool stats{};std::array<bool,2> stats_used{};std::array<double,3> stat_sums{};uint64_t stat_frames{};} gpu_pass;
    // The harness resets both reports when its sampling window opens and stops them when it closes.
    bool timing_reports_active=true;
    void set_timing_reports(bool active){timing_reports_active=active;if(!active)return;
        gpu_pass.passes.clear();gpu_pass.frames=0;gpu_pass.frame_ms=0;gpu_pass.stat_sums={};gpu_pass.stat_frames=0;gpu_pass.target={};gpu_pass.armed={};record_laps.laps.clear();record_laps.lap_cycles.clear();record_laps.counters.clear();record_laps.frames=0;record_laps.open=nullptr;}
    void gpu_pass_mark(VkCommandBuffer cmd,const char* name){if(!gpu_pass.pool)return;uint32_t s=slot_index;
        if(std::strcmp(name,"frame begin")==0){vkCmdResetQueryPool(cmd,gpu_pass.pool,s*GpuPassTiming::capacity,GpuPassTiming::capacity);gpu_pass.used[s]=0;gpu_pass.armed[s]=false;gpu_pass.target[s]=0;
            if(gpu_pass.stats){vkCmdResetQueryPool(cmd,gpu_pass.stats,s,1);gpu_pass.stats_used[s]=false;}}
        auto& used=gpu_pass.used[s];if(used>=GpuPassTiming::capacity)return;
        vkCmdWriteTimestamp2(cmd,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,gpu_pass.pool,s*GpuPassTiming::capacity+used);gpu_pass.names[s][used++]=name;
        if(std::strcmp(name,"frame end")==0)gpu_pass.armed[s]=true;}
    // Only a frame that reached "frame end" and was submitted is read, after its timeline value completes.
    void gpu_pass_submitted(uint32_t s,uint64_t completion){if(gpu_pass.pool&&gpu_pass.armed[s]){gpu_pass.target[s]=completion;gpu_pass.armed[s]=false;}}
    void sample_gpu_pass(uint32_t s,uint64_t complete){if(!gpu_pass.pool||!gpu_pass.target[s]||complete<gpu_pass.target[s])return;gpu_pass.target[s]=0;uint32_t used=gpu_pass.used[s];if(used<2||!timing_reports_active)return;
        std::array<uint64_t,GpuPassTiming::capacity*2> values{};
        if(vkGetQueryPoolResults(device,gpu_pass.pool,s*GpuPassTiming::capacity,used,sizeof(uint64_t)*2*used,values.data(),16,VK_QUERY_RESULT_64_BIT|VK_QUERY_RESULT_WITH_AVAILABILITY_BIT)!=VK_SUCCESS)return;
        for(uint32_t i=0;i<used;++i)if(!values[i*2+1])return;
        if(gpu_pass.stats&&gpu_pass.stats_used[s]){std::array<uint64_t,4> st{};if(vkGetQueryPoolResults(device,gpu_pass.stats,s,1,sizeof(st),st.data(),sizeof(st),VK_QUERY_RESULT_64_BIT|VK_QUERY_RESULT_WITH_AVAILABILITY_BIT)==VK_SUCCESS&&st[3]){for(int k=0;k<3;++k)gpu_pass.stat_sums[k]+=double(st[k]);++gpu_pass.stat_frames;}}
        uint64_t mask=timestamp_bits>=64?~uint64_t(0):(uint64_t(1)<<timestamp_bits)-1;auto ms=[&](uint32_t a,uint32_t b){return double((values[b*2]-values[a*2])&mask)*timestamp_period/1000000.0;};
        for(uint32_t i=0;i+1<used;++i){const char* name=gpu_pass.names[s][i];auto it=std::find_if(gpu_pass.passes.begin(),gpu_pass.passes.end(),[&](const auto& p){return p.first==name;});
            if(it==gpu_pass.passes.end()){gpu_pass.passes.push_back({name,{0.0,0}});it=gpu_pass.passes.end()-1;}it->second.first+=ms(i,i+1);++it->second.second;}
        gpu_pass.frame_ms+=ms(0,used-1);++gpu_pass.frames;}
    // SE_VULKAN_RECORD_TIMING=<file>: CPU recording time between frame marks and the extra cpu_lap
    // points inside preparation, attributed to the earlier name. The "frame begin" interval spans the
    // managed frame, so it is not counted. Written as JSON at shutdown.
    struct RecordLaps{bool enabled{};std::string path;std::chrono::steady_clock::time_point at{};const char* open{};uint64_t frames{},cycles_at{};std::vector<std::pair<std::string,double>> lap_cycles;
        std::vector<std::pair<std::string,std::pair<double,uint64_t>>> laps,counters;} record_laps;
    // Counts and off-lap times next to the laps (C1 step 0), averaged per recorded frame in the report.
    void record_count(const char* name,double value){if(!record_laps.enabled||!timing_reports_active)return;auto& c=record_laps.counters;
        auto it=std::find_if(c.begin(),c.end(),[&](const auto& l){return l.first==name;});if(it==c.end()){c.push_back({name,{0.0,0}});it=c.end()-1;}it->second.first+=value;++it->second.second;}
    static uint64_t thread_cycles(){
#ifdef _WIN32
        ULONG64 c{};QueryThreadCycleTime(GetCurrentThread(),&c);return c;
#else
        return 0;
#endif
    }
    void cpu_lap(const char* name){if(!record_laps.enabled)return;auto now=std::chrono::steady_clock::now();uint64_t cycles=thread_cycles();auto& r=record_laps;
        if(r.open&&timing_reports_active&&std::strcmp(r.open,"frame begin")!=0){double us=std::chrono::duration<double,std::micro>(now-r.at).count();auto it=std::find_if(r.laps.begin(),r.laps.end(),[&](const auto& l){return l.first==r.open;});
            if(it==r.laps.end()){r.laps.push_back({r.open,{0.0,0}});r.lap_cycles.push_back({r.open,0.0});it=r.laps.end()-1;}it->second.first+=us;++it->second.second;r.lap_cycles[size_t(it-r.laps.begin())].second+=double(cycles-r.cycles_at);}
        r.at=now;r.cycles_at=cycles;r.open=name;if(std::strcmp(name,"frame end")==0){r.open=nullptr;if(timing_reports_active)++r.frames;}}
    // Workers recording secondaries (parallel NEW main) must not write marks into the primary command buffer.
    static inline thread_local bool tl_suppress_marks=false;
    // Per-thread spot recording split (cull, CPU-listed casters, GPU-scene pass batches); the GPU spot path keeps it per plan.
    struct SpotSplit{uint64_t prepare_cycles,cpu_cycles,pass_cycles;uint32_t cpu_draws,pass_draws;};
    static inline thread_local SpotSplit spot_split{};
    void frame_mark(const char* name){if(tl_suppress_marks)return;if(barrier_census::enabled){barrier_census::mark=name;if(std::strcmp(name,"frame begin")==0){std::lock_guard guard(barrier_census::lock);++barrier_census::frames;}}auto cmd=slots[slot_index].command;gpu_mark(cmd,name,next_completion+1);gpu_pass_mark(cmd,name);cpu_lap(name);
        if(profile_markers && vkCmdBeginDebugUtilsLabelEXT && vkCmdEndDebugUtilsLabelEXT){
            if(profile_label_open)vkCmdEndDebugUtilsLabelEXT(cmd);
            VkDebugUtilsLabelEXT label{VK_STRUCTURE_TYPE_DEBUG_UTILS_LABEL_EXT};label.pLabelName=name;
            vkCmdBeginDebugUtilsLabelEXT(cmd,&label);profile_label_open=true;
        }
    }
    std::string gpu_fault_report(){
        std::string r;uint64_t complete=0;if(device)vkGetSemaphoreCounterValue(device,timeline,&complete);
        r+="; submitted timeline "+std::to_string(next_completion)+", completed "+std::to_string(complete);
        if(!gpu_checkpoints)r+="; GPU checkpoints unavailable";
        else{uint32_t n=0;vkGetQueueCheckpointDataNV(queue,&n,nullptr);std::vector<VkCheckpointDataNV> data(n,VkCheckpointDataNV{VK_STRUCTURE_TYPE_CHECKPOINT_DATA_NV});if(n)vkGetQueueCheckpointDataNV(queue,&n,data.data());
            if(!n)r+="; no GPU checkpoints reported";
            for(uint32_t i=0;i<n;++i){auto* m=static_cast<const GpuMark*>(data[i].pCheckpointMarker);const char* stage=data[i].stage==VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT?"started":data[i].stage==VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT?"finished":"stage";
                r+="; GPU last "+std::string(stage)+": "+(m && m->name?m->name:"?")+" (timeline "+std::to_string(m?m->value:0)+")";}}
        if(gpu_fault){VkDeviceFaultCountsEXT counts{VK_STRUCTURE_TYPE_DEVICE_FAULT_COUNTS_EXT};if(vkGetDeviceFaultInfoEXT(device,&counts,nullptr)==VK_SUCCESS){
            std::vector<VkDeviceFaultAddressInfoEXT> addresses(counts.addressInfoCount);std::vector<VkDeviceFaultVendorInfoEXT> vendor(counts.vendorInfoCount);counts.vendorBinarySize=0;
            VkDeviceFaultInfoEXT info{VK_STRUCTURE_TYPE_DEVICE_FAULT_INFO_EXT};info.pAddressInfos=addresses.empty()?nullptr:addresses.data();info.pVendorInfos=vendor.empty()?nullptr:vendor.data();
            auto result=vkGetDeviceFaultInfoEXT(device,&counts,&info);if(result==VK_SUCCESS || result==VK_INCOMPLETE){r+="; device fault: "+std::string(info.description);
                static const char* kinds[]{"none","invalid read","invalid write","invalid execute","unknown instruction","invalid instruction","instruction fault"};
                for(uint32_t i=0;i<counts.addressInfoCount;++i){char text[96];std::snprintf(text,sizeof(text)," [%s 0x%llx +/-0x%llx]",addresses[i].addressType<7?kinds[addresses[i].addressType]:"address",(unsigned long long)addresses[i].reportedAddress,(unsigned long long)addresses[i].addressPrecision);r+=text;}
                for(uint32_t i=0;i<counts.vendorInfoCount;++i)r+=" [vendor "+std::string(vendor[i].description)+" code "+std::to_string(vendor[i].vendorFaultCode)+" data "+std::to_string(vendor[i].vendorFaultData)+"]";}}
            else r+="; device fault info unavailable";}
        else r+="; VK_EXT_device_fault unavailable";
        return r;
    }
    void check_gpu(VkResult result,const char* operation){if(result==VK_ERROR_DEVICE_LOST){device_lost=true;stats.device_lost=1;throw std::runtime_error(std::string(operation)+" failed (VkResult -4, device lost)"+gpu_fault_report());}check(result,operation);}
    SevkWorkStats work{sizeof(SevkWorkStats),SEVK_ABI_VERSION};
    SevkPerformanceStats performance{sizeof(SevkPerformanceStats),SEVK_ABI_VERSION};
    ~Renderer() { descriptor_sites::write(); cleanup(); }
    static VKAPI_ATTR VkBool32 VKAPI_CALL on_debug(VkDebugUtilsMessageSeverityFlagBitsEXT severity,
        VkDebugUtilsMessageTypeFlagsEXT, const VkDebugUtilsMessengerCallbackDataEXT* data, void* user) {
        auto* r = static_cast<Renderer*>(user);
        if (r) {
            if (severity & VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT) {
                ++r->stats.validation_errors;
                r->last_validation_error=data && data->pMessage?std::string(data->pMessage).substr(0,500):"Vulkan validation error";
                if(r->stats.validation_errors<=16 && data && data->pMessage) std::fprintf(stderr,"SE-Vulkan validation: %s\n",data->pMessage);
                if (r->stats.validation_errors <= 4 && data) {
                    for (uint32_t i = 0; i < data->objectCount; ++i) {
                        const auto& object = data->pObjects[i];
                        std::fprintf(stderr, "SE-Vulkan validation object: type=%d handle=%llx name=%s\n",
                            int(object.objectType), static_cast<unsigned long long>(object.objectHandle),
                            object.pObjectName ? object.pObjectName : "(unnamed)");
                    }
                }
#if defined(_WIN32)
                // The first errors name their caller: each native frame's nearest export (no PDB ships), so the outermost
                // sevk_ frame is the API call that triggered it.
                if(r->stats.validation_errors<=4){
                    static std::mutex symbols_mutex;std::lock_guard symbols_lock(symbols_mutex);
                    HANDLE process=GetCurrentProcess();static bool symbols=SymInitialize(process,nullptr,TRUE);
                    void* frames[48]{};USHORT count=CaptureStackBackTrace(1,48,frames,nullptr);
                    alignas(SYMBOL_INFO) char storage[sizeof(SYMBOL_INFO)+256]{};auto* info=reinterpret_cast<SYMBOL_INFO*>(storage);
                    for(USHORT i=0;i<count;++i){
                        info->SizeOfStruct=sizeof(SYMBOL_INFO);info->MaxNameLen=255;DWORD64 offset=0;
                        HMODULE module{};char path[MAX_PATH]{};
                        if(GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,static_cast<LPCSTR>(frames[i]),&module))GetModuleFileNameA(module,path,MAX_PATH);
                        const char* name=std::strrchr(path,'\\');name=name?name+1:path;
                        bool resolved=symbols&&SymFromAddr(process,DWORD64(frames[i]),&offset,info);
                        std::fprintf(stderr,"  #%u %s!%s+0x%llx (rva 0x%llx)\n",unsigned(i),name,resolved?info->Name:"?",static_cast<unsigned long long>(offset),static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(frames[i])-reinterpret_cast<uintptr_t>(module)));}
                    std::fflush(stderr);}
#endif
                if(active_buffer_destroy)std::fprintf(stderr,"SE-Vulkan buffer destruction owner: %s:%u (%s), bytes=%llu usage=0x%x\n",active_buffer_destroy_source.file_name(),active_buffer_destroy_source.line(),active_buffer_destroy_source.function_name(),static_cast<unsigned long long>(active_buffer_destroy->bytes),active_buffer_destroy->usage);
            }
            r->recent_validation = data && data->pMessage ? std::string(data->pMessage).substr(0, 500) : "Vulkan validation message";
        }
        return VK_FALSE;
    }
    void destroy_buffer(Buffer& b,std::source_location source=std::source_location::current()) {
        if(b.handle && batch_command) upload_slots[upload_index].pending.push_back(b);
        else if (b.handle) {
            active_buffer_destroy=&b;active_buffer_destroy_source=source;
            vmaDestroyBuffer(allocator, b.handle, b.memory);
            active_buffer_destroy=nullptr;
        }
        b = {};
    }
    void destroy_image(Image& image) {
        if (image.alias) { if (image.view) vkDestroyImageView(device, image.view, nullptr); image = {}; return; }
        if (image.view) vkDestroyImageView(device, image.view, nullptr);
        if (image.handle) vmaDestroyImage(allocator, image.handle, image.memory);
        image = {};
    }
    void destroy_texture(Texture& t) {
        if (t.descriptor) vkFreeDescriptorSets(device, descriptors, 1, &t.descriptor);
        if (t.sprite_descriptor) vkFreeDescriptorSets(device, descriptors, 1, &t.sprite_descriptor);
        if (t.attachment) vkDestroyImageView(device,t.attachment,nullptr);
        for(auto view:t.detail_views)if(view)vkDestroyImageView(device,view,nullptr);
        destroy_image(t.image); t = {};
    }
    uint32_t model_mip_skip{};
    VkImageView model_texture_view(uint64_t id) const {
        const auto& texture=textures.at(id);
        auto detail=model_mip_skip?texture.detail_views[model_mip_skip-1]:VK_NULL_HANDLE;
        return detail?detail:texture.image.view;
    }
    void set_model_texture_quality(uint32_t skip) {
        if(recording||skip>2)throw std::runtime_error("invalid model texture quality");
        if(skip==model_mip_skip)return;
        model_mip_skip=skip;
        recycle_cached_materials();
        opaque_stock.materials_dirty={true,true};
        saved_shadows=false;shadow_image_mask=0;
        std::fill(std::begin(spots.frozen_ready),std::end(spots.frozen_ready),0);
    }
    void release_geometry(std::vector<GeometryPage>& pages,uint32_t page,VmaVirtualAllocation allocation){
        auto& p=pages.at(page);vmaVirtualFree(p.block,allocation);VmaStatistics stats{};vmaGetVirtualBlockStatistics(p.block,&stats);
        if(!stats.allocationCount){destroy_buffer(p.buffer);vmaDestroyVirtualBlock(p.block);p={};}
    }
    void destroy_mesh(Mesh& m) {
        if(m.geometry_owner){auto owner=std::move(m.geometry_owner);m={};if(owner.use_count()==1)destroy_mesh(*owner);return;}
        if(m.vertex_allocation)release_geometry(world.vertex_pages,m.vertex_page,m.vertex_allocation);else destroy_buffer(m.vertices);
        if(m.index_allocation)release_geometry(world.index_pages,m.index_page,m.index_allocation);else destroy_buffer(m.indices);
        m={};
    }
    // Pipeline report only: time in wait()'s upload flush and in the semaphore wait, and how many flushes.
    uint64_t wait_flush_us{},wait_sem_us{},wait_flushes{};
    void wait(uint64_t value) {
        if(batch_command){auto at=std::chrono::steady_clock::now();flush_uploads();wait_flush_us+=tl_since(at);++wait_flushes;}
        if (!value) return;
        auto at=std::chrono::steady_clock::now();
        wait_timeline(timeline,value,"wait GPU timeline");wait_sem_us+=tl_since(at);
    }
    // Shadow masks end_frame leaves for the next frame: a pending resolution
    // change clears the cache, then render_world adds this frame's updates.
    // Unscheduled shadows depend on the frame's casters and are not predicted.
    bool predict_shadow_masks(uint32_t& cache,uint32_t& update)const{
        uint32_t mask=shadow_resolution==requested_shadow_resolution?shadow_image_mask:0u,all=(1u<<shadow_count)-1;
        update=shadow_update_mask;if(!scheduled_shadows)return false;update|=all&~mask;cache=(mask|update)&all;return true;
    }
    SevkShadowFeedback shadow_feedback(){
        SevkShadowFeedback out{sizeof(SevkShadowFeedback),SEVK_ABI_VERSION};uint64_t complete=0;check_gpu(vkGetSemaphoreCounterValue(device,timeline,&complete),"shadow feedback completion");
        for(uint32_t i=0;i<2;++i)if(slots[i].completion<=complete)sample_shadow_usage(i);out.completion=shadow_usage.latest;for(auto& view:shadow_usage.pixels)for(uint32_t c=0;c<8;++c)out.pixels[c]+=view[c];
        out.update_mask=shadow_update_mask;out.valid_mask=shadow_valid_mask;return out;
    }
    void publish_launch_snapshot(){
        collect();std::lock_guard lock(snapshot_mutex);auto& s=snapshot;s.resolution=resolution_stats;uint32_t cache=0,update=0;s.cache_valid=predict_shadow_masks(cache,update);
        s.shadow=shadow_feedback();s.shadow.update_mask=update;s.cache_mask=cache;s.cache_count=shadow_count;
        s.occlusion=occlusion.completed;s.occlusion_token=occlusion.completed_token;s.flares=flares.completed;s.render_fraction=render_fraction;
        s.probe_stats=probes.stats;s.probe_stats.size=sizeof(SevkProbeStats);s.probe_stats.abi_version=SEVK_ABI_VERSION;s.probe_stats.ready=probes.ready;s.probe_stats.next_face=probes.face;
        s.probe_schedule=SevkProbeScheduleStats{sizeof(SevkProbeScheduleStats),SEVK_ABI_VERSION};s.probe_schedule.stage=probes.stage;s.probe_schedule.busy=probes.stage!=0;s.probe_schedule.cycles=probes.stats.cycles;
        snapshot_published.store(true,std::memory_order_release);
    }
    // The fraction an active upscaler imposes (what ngx_apply_scale and fsr_apply_scale set), or none.
    static std::optional<float> upscaler_fraction(){if(picture_enlarging())return picture_scale().load(std::memory_order_acquire);{auto& n=ngx_request();std::lock_guard l(n.mu);if(n.enabled&&!n.directory.empty())return std::clamp(ngx_scale(n.mode),.25f,1.f);}{auto& f=fsr_request();std::lock_guard l(f.mu);if(f.enabled&&!f.directory.empty())return std::clamp(fsr_scale(f.mode),.25f,1.f);}return upscaler_external_fraction();}
    static bool upscaler_requested(){{auto& n=ngx_request();std::lock_guard l(n.mu);if(n.enabled&&!n.directory.empty())return true;}{auto& f=fsr_request();std::lock_guard l(f.mu);if(f.enabled&&!f.directory.empty())return true;}return upscaler_external_fraction().has_value();}
    // Ordinary calls: recording finished, then deferred calls in issue order.
    void await_recording(std::unique_lock<std::mutex>& lock){wait_record(lock,[&]{return !record_pending&&!record_running;});if(record_failed){record_failed=false;throw std::runtime_error(record_error);}}
    // Deferred calls replay on the first ordinary call after recording; the pipeline report times them.
    uint64_t deferred_flushes{},deferred_calls{},deferred_us{};
    void flush_deferred(){std::vector<DeferredCall> work;{std::lock_guard q(deferred_mutex);work.swap(deferred);}if(work.empty())return;auto flush_at=std::chrono::steady_clock::now();
        for(auto& call:work)if(call.fn(*this))throw std::runtime_error("deferred native call failed");++deferred_flushes;deferred_calls+=work.size();deferred_us+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-flush_at).count());}
    // Scene-only deferred calls, in issue order; the rest stay queued for the next full flush.
    void flush_deferred_scene(){std::vector<DeferredCall> work;{std::lock_guard q(deferred_mutex);auto rest=std::stable_partition(deferred.begin(),deferred.end(),[](const DeferredCall& d){return !d.scene;});
        for(auto it=rest;it!=deferred.end();++it)work.push_back(std::move(*it));deferred.erase(rest,deferred.end());}
        for(auto& call:work)if(call.fn(*this))throw std::runtime_error("deferred scene call failed");}
    // Starts end_frame on a worker; the caller holds api_mutex, so the worker
    // runs only after this call returns, and before any later ordinary call.
    std::chrono::steady_clock::time_point last_record_end{};bool gap_open{};
    bool tl_waited_call{},tl_waited_frame{};void gap_mark(const char* name){if(!gap_open||!last_record_end.time_since_epoch().count())return;record_count(name,std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-last_record_end).count());}
    int end_frame_async(){
        if(!recording||!world.current().queued)return end_frame();
        gap_mark("gap at launch us");if(tl_waited_frame)gap_mark("gap waited frame launch us");tl_waited_frame=false;gap_open=false;{std::lock_guard lock(gate_mutex);launches.fetch_add(1);}gate_cv.notify_all();
        if(last_record_end.time_since_epoch().count())record_count("launch gap us",std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-last_record_end).count());
        publish_launch_snapshot();uint32_t predicted=snapshot.cache_mask;bool checked=snapshot.cache_valid;
        {std::lock_guard q(deferred_mutex);record_in_flight=true;}record_pending=true;tl_launch=std::chrono::steady_clock::now();tl_pipelined=true;
        auto output=reflex_frame;
        record_stage.start([this,predicted,checked,output]{
            sevk_reflex::OutputScope reflex_scope(this,output);
            auto entered=std::chrono::steady_clock::now();launch_lap_us[0]+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(entered-tl_launch).count());
            // Critical-path probe (diagnostic): SE_VULKAN_DEBUG_SPIN_RECORD_US busy-waits at the start of each recording.
            if(static const long long spin=[]{const char* v=std::getenv("SE_VULKAN_DEBUG_SPIN_RECORD_US");return v?std::atoll(v):0ll;}();spin>0){auto until=std::chrono::steady_clock::now()+std::chrono::microseconds(spin);while(std::chrono::steady_clock::now()<until){}}
            std::unique_lock lock(api_mutex);record_pending=false;record_running=true;launch_lap_us[1]+=tl_since(entered);
            tl_recording_thread=true;sevk_jobs::tl_pacing_stage=true;record_lock=&lock;if(early_release)world.recording_submission=int32_t(world.active_submission);
            bool failed=false;
            try{
                // Fault switch (diagnostic): SE_VULKAN_DEBUG_RECORD_FAIL=N fails the Nth pipelined recording with its frame open.
                if(static const long long fail=[]{const char* v=std::getenv("SE_VULKAN_DEBUG_RECORD_FAIL");return v?std::atoll(v):0ll;}();fail>0&&(long long)pipelined_frames+1==fail)throw std::runtime_error("SE_VULKAN_DEBUG_RECORD_FAIL: deliberate recording failure");
                end_frame();tl_post(3);++pipelined_frames;if(checked&&(shadow_image_mask&((1u<<shadow_count)-1))!=predicted)++pipelined_mask_mismatches;}
            catch(const std::exception& e){record_error=e.what();record_failed=failed=true;}catch(...){record_error="unknown native Vulkan error";record_failed=failed=true;}
            // std::mutex is not fair: the next frame's back-to-back scene calls could keep winning api_mutex while the
            // finished recording waits for it. Scene calls see relock_wanted and yield (call_scene) until it is in.
            if(!lock.owns_lock()){auto relock=std::chrono::steady_clock::now();relock_wanted.store(true,std::memory_order_release);lock.lock();relock_wanted.store(false,std::memory_order_release);launch_lap_us[4]+=tl_since(relock);}
            if(failed&&recording)drop_failed_frame(record_error);
            auto cleanup=std::chrono::steady_clock::now();record_lock=nullptr;world.recording_submission=-1;tl_recording_thread=false;rec_view.valid=false;retire_recording_view();record_released.store(false,std::memory_order_release);
            report_cells_emit();record_count("off-lap view cleanup us",std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-cleanup).count());
            {std::lock_guard s(snapshot_mutex);snapshot.work=work;}
            {std::lock_guard q(deferred_mutex);record_in_flight=false;}record_running=false;tl_post(4);last_record_end=std::chrono::steady_clock::now();gap_open=true;tl_pipelined=false;tl_record_end_us+=tl_since(tl_launch);++tl_record_ends;lock.unlock();record_cv.notify_all();});
        return 0;
    }
    void collect() {
        uint64_t complete = 0; check_gpu(vkGetSemaphoreCounterValue(device, timeline, &complete), "query GPU timeline");
        ray_collect(complete);
        guest_collect(complete);
        tenant_collect(complete);
        gpu_owner_resolve_generations(complete);post_collect(complete);
        stats.completed_timeline = complete;
        for(uint32_t i=0;i<2;++i)sample_gpu_pass(i,complete);
        for(uint32_t i=0;i<2;++i)if(slots[i].completion<=complete){sample_timing(i);sample_occlusion(i);sample_shadow_usage(i);if(world.slots[i].material_stale)release_cached_materials(world.slots[i]);else release_dirty_materials(world.slots[i]);}
        for(auto it=retired_views.begin();it!=retired_views.end();){if(it->first<=complete){vkDestroyImageView(device,it->second,nullptr);it=retired_views.erase(it);}else ++it;}
        for(auto it=world.atlas_transients.begin();it!=world.atlas_transients.end();){if(it->completion<=complete){for(auto v:it->views)vkDestroyImageView(device,v,nullptr);for(auto set:it->sets)check(vkFreeDescriptorSets(device,descriptors,1,&set),"free completed atlas descriptors");it=world.atlas_transients.erase(it);}else ++it;}
        // One compacting pass: fast flight retires tens of thousands of voxel meshes, and erasing them one at a
        // time moved the rest of the vector each time (a single collect took about 0.5 s).
        {auto keep=retired.begin();for(auto it=retired.begin();it!=retired.end();++it){
            if(it->completion<=complete){destroy_texture(it->texture);destroy_mesh(it->mesh);}else{if(keep!=it)*keep=std::move(*it);++keep;}}
        retired.erase(keep,retired.end());}
    }
    // Allocation failures name the request and VMA's per-heap totals (its own blocks and allocations against its budget
    // estimate; VK_EXT_memory_budget is not enabled, so other processes' use is not seen). Photo-mode voxels hit
    // VK_ERROR_OUT_OF_DEVICE_MEMORY at the end of a world load with no size to tell a full heap from a runaway request.
    std::atomic<uint64_t> budget_fallbacks{};
    static std::string hex_flags(uint32_t v){char text[16];std::snprintf(text,sizeof(text),"%X",v);return text;}
    std::string memory_report(){
        if(!allocator)return "no allocator";
        const VkPhysicalDeviceMemoryProperties* props{};vmaGetMemoryProperties(allocator,&props);
        VmaBudget budgets[VK_MAX_MEMORY_HEAPS]{};vmaGetHeapBudgets(allocator,budgets);std::string text="heaps";
        auto mib=[](VkDeviceSize b){return std::to_string(b>>20)+" MiB";};
        for(uint32_t h=0;h<props->memoryHeapCount;++h){const auto& b=budgets[h];
            text+=" ["+std::to_string(h)+(props->memoryHeaps[h].flags&VK_MEMORY_HEAP_DEVICE_LOCAL_BIT?" device":" host")+" size "+mib(props->memoryHeaps[h].size)
                +": blocks "+mib(b.statistics.blockBytes)+" in "+std::to_string(b.statistics.blockCount)+", allocations "+mib(b.statistics.allocationBytes)+" in "+std::to_string(b.statistics.allocationCount)
                +", budget "+mib(b.budget)+"]";}
        return text;
    }
    Buffer make_buffer(VkDeviceSize bytes, VkBufferUsageFlags usage, bool host, bool cpu_read=false,bool device_local=false) {
        if(lazy_batch_open())batching_uploads=true;
        if(batching_uploads && host && usage==VK_BUFFER_USAGE_TRANSFER_SRC_BIT) {
            if(batch_command){uint64_t pending=0;for(const auto& b:upload_slots[upload_index].pending)if(b.usage==VK_BUFFER_USAGE_TRANSFER_SRC_BIT)pending+=b.bytes;
                if(pending+bytes>64*1024*1024)flush_uploads();}
            ensure_upload_command();auto& slot=upload_slots[upload_index];
            auto found=std::find_if(slot.reusable.begin(),slot.reusable.end(),[bytes](const auto& b){return b.bytes>=bytes;});
            if(found!=slot.reusable.end()){Buffer result=*found;slot.cached_bytes-=result.bytes;slot.reusable.erase(found);return result;}
        }
        Buffer result;
        VkBufferCreateInfo info{ VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO }; info.size = bytes; info.usage = usage; info.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        VmaAllocationCreateInfo memory{}; memory.usage = VMA_MEMORY_USAGE_AUTO;
        if (host){memory.flags=(cpu_read?VMA_ALLOCATION_CREATE_HOST_ACCESS_RANDOM_BIT:VMA_ALLOCATION_CREATE_HOST_ACCESS_SEQUENTIAL_WRITE_BIT)|VMA_ALLOCATION_CREATE_MAPPED_BIT;
            if(cpu_read)memory.requiredFlags=VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT|VK_MEMORY_PROPERTY_HOST_CACHED_BIT;}
        if(device_local){memory.usage=VMA_MEMORY_USAGE_AUTO_PREFER_DEVICE;memory.requiredFlags=VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT|(host?VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT:0);memory.flags=host?(VMA_ALLOCATION_CREATE_HOST_ACCESS_SEQUENTIAL_WRITE_BIT|VMA_ALLOCATION_CREATE_MAPPED_BIT):0;}
        // Stay inside each heap's budget: when VRAM is at budget VMA moves on to the next allowed memory type (system
        // memory) instead of overcommitting VRAM. Photo-mode voxels (about 35,000 LOD0 asteroid cells) put 15.0 GB of
        // buffers on a 16 GB card's 12.8 GB budget; the next buffer that had to be device-local then failed with
        // VK_ERROR_OUT_OF_DEVICE_MEMORY. DX11 survives the same cells because D3D11 pages the overflow to system memory.
        // A request that still fails retries without the budget, then (device-local preference) without requiring VRAM.
        memory.flags|=VMA_ALLOCATION_CREATE_WITHIN_BUDGET_BIT;
        VmaAllocationInfo allocation{};
        VkResult made=vmaCreateBuffer(allocator, &info, &memory, &result.handle, &result.memory, &allocation);
        if(made==VK_ERROR_OUT_OF_DEVICE_MEMORY||made==VK_ERROR_OUT_OF_HOST_MEMORY){memory.flags&=~VMA_ALLOCATION_CREATE_WITHIN_BUDGET_BIT;
            if(device_local)memory.requiredFlags&=~VkMemoryPropertyFlags(VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            made=vmaCreateBuffer(allocator, &info, &memory, &result.handle, &result.memory, &allocation);if(made==VK_SUCCESS)++budget_fallbacks;}
        if(made!=VK_SUCCESS)
            throw std::runtime_error("allocate buffer failed (VkResult "+std::to_string(int(made))+"): "+std::to_string(bytes)+" bytes, usage 0x"+hex_flags(usage)+(host?(cpu_read?", host readback":", host write"):"")+(device_local?", device-local":"")+"; "+memory_report());
        result.mapped = allocation.pMappedData; result.bytes=bytes;result.usage=usage;return result;
    }
    Image make_image(uint32_t width, uint32_t height, VkFormat format, VkImageUsageFlags usage, VkImageAspectFlags aspect, uint32_t mip_count = 1,uint32_t layers=1,bool array_view=false) {
        Image result;
        VkImageCreateInfo image{ VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO }; image.imageType = VK_IMAGE_TYPE_2D; image.format = format;
        image.extent = { width, height, 1 }; image.mipLevels = mip_count; image.arrayLayers = layers; image.samples = VK_SAMPLE_COUNT_1_BIT;
        if(format==VK_FORMAT_R8G8B8A8_UNORM)image.flags|=VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT;
        if(layers==6 && !array_view)image.flags|=VK_IMAGE_CREATE_CUBE_COMPATIBLE_BIT;
        image.tiling = VK_IMAGE_TILING_OPTIMAL; image.usage = usage; image.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        VmaAllocationCreateInfo memory{}; memory.usage = VMA_MEMORY_USAGE_AUTO_PREFER_DEVICE;
        if(VkResult made=vmaCreateImage(allocator, &image, &memory, &result.handle, &result.memory, nullptr);made!=VK_SUCCESS)
            throw std::runtime_error("allocate image failed (VkResult "+std::to_string(int(made))+"): "+std::to_string(width)+"x"+std::to_string(height)+" format "+std::to_string(int(format))+", "+std::to_string(mip_count)+" mips, "+std::to_string(layers)+" layers; "+memory_report());
        VkImageViewCreateInfo view{ VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO }; view.image = result.handle; view.viewType = array_view?VK_IMAGE_VIEW_TYPE_2D_ARRAY:(layers==6?VK_IMAGE_VIEW_TYPE_CUBE:VK_IMAGE_VIEW_TYPE_2D);
        view.format = format; view.subresourceRange = { aspect, 0, mip_count, 0, layers };
        try { check(vkCreateImageView(device, &view, nullptr, &result.view), "create image view"); }
        catch (...) { vmaDestroyImage(allocator, result.handle, result.memory); throw; }
        return result;
    }
    VkDescriptorSet allocate_set(VkDescriptorSetLayout layout) {
        VkDescriptorSetAllocateInfo info{ VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO }; info.descriptorPool = descriptors;
        info.descriptorSetCount = 1; info.pSetLayouts = &layout;
        VkDescriptorSet result{}; check(vkAllocateDescriptorSets(device, &info, &result), "allocate descriptor set"); return result;
    }
    static void barrier(VkCommandBuffer cmd, VkImage image, VkImageLayout old_layout, VkImageLayout new_layout,
        VkImageAspectFlags aspect, VkPipelineStageFlags2 source, VkAccessFlags2 source_access,
        VkPipelineStageFlags2 destination, VkAccessFlags2 destination_access, uint32_t mip_count = 1,uint32_t layers=1) {
        VkImageMemoryBarrier2 b{ VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2 }; b.srcStageMask = source; b.srcAccessMask = source_access;
        b.dstStageMask = destination; b.dstAccessMask = destination_access; b.oldLayout = old_layout; b.newLayout = new_layout;
        b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED; b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED; b.image = image;
        b.subresourceRange = { aspect, 0, mip_count, 0, layers };
        VkDependencyInfo dependency{ VK_STRUCTURE_TYPE_DEPENDENCY_INFO }; dependency.imageMemoryBarrierCount = 1; dependency.pImageMemoryBarriers = &b;
        vkCmdPipelineBarrier2(cmd, &dependency);
    }
    // A cascade image may be one layer of the CSM array (alias): its barriers cover only that layer.
    static void shadow_barrier(VkCommandBuffer cmd, const Image& image, VkImageLayout old_layout, VkImageLayout new_layout,
        VkImageAspectFlags aspect, VkPipelineStageFlags2 source, VkAccessFlags2 source_access,
        VkPipelineStageFlags2 destination, VkAccessFlags2 destination_access) {
        VkImageMemoryBarrier2 b{ VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2 }; b.srcStageMask = source; b.srcAccessMask = source_access;
        b.dstStageMask = destination; b.dstAccessMask = destination_access; b.oldLayout = old_layout; b.newLayout = new_layout;
        b.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED; b.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED; b.image = image.handle;
        b.subresourceRange = { aspect, 0, 1, image.layer, 1 };
        VkDependencyInfo dependency{ VK_STRUCTURE_TYPE_DEPENDENCY_INFO }; dependency.imageMemoryBarrierCount = 1; dependency.pImageMemoryBarriers = &b;
        vkCmdPipelineBarrier2(cmd, &dependency);
    }
    template<class Record> void immediate(Record&& record) {
        if(lazy_batch_open())batching_uploads=true;
        if(batching_uploads){ensure_upload_command();record(batch_command);return;}
        VkCommandBufferAllocateInfo allocate{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO }; allocate.commandPool = upload_pool;
        allocate.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY; allocate.commandBufferCount = 1;
        VkCommandBuffer cmd{}; check(vkAllocateCommandBuffers(device, &allocate, &cmd), "allocate upload command");
        try {
            VkCommandBufferBeginInfo begin{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO }; begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            check(vkBeginCommandBuffer(cmd, &begin), "begin upload"); record(cmd); check(vkEndCommandBuffer(cmd), "end upload");
            VkCommandBufferSubmitInfo command{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO }; command.commandBuffer = cmd;
            uint64_t completion = ++next_completion;
            VkSemaphoreSubmitInfo signal{ VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO }; signal.semaphore = timeline; signal.value = completion; signal.stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
            VkSubmitInfo2 submit{ VK_STRUCTURE_TYPE_SUBMIT_INFO_2 }; submit.commandBufferInfoCount = 1; submit.pCommandBufferInfos = &command;
            submit.signalSemaphoreInfoCount = 1; submit.pSignalSemaphoreInfos = &signal;
            join_present();check(reflex_submit(queue,submit,sevk_reflex::output_for(this)), "submit upload"); wait(completion);
        } catch (...) { vkFreeCommandBuffers(device, upload_pool, 1, &cmd); throw; }
        vkFreeCommandBuffers(device, upload_pool, 1, &cmd);
    }
    #include "upload_batches.inc"
    void init(const SevkCreateInfo& info) {
        if (!info.shader_directory || !*info.shader_directory) throw std::runtime_error("shader_directory is required");
        shader_directory = info.shader_directory; cache_directory = info.cache_directory ? info.cache_directory : "";
        anisotropy_samples = info.reserved==4||info.reserved==8||info.reserved==16 ? info.reserved : 1u;
        const char* tile_env=std::getenv("SE_VULKAN_LIGHT_TILES");// GPU tiled light selection (stock PrepareLights) is on unless SE_VULKAN_LIGHT_TILES=0; the all-lights list stays the reference.
        light_tiles.requested=!(tile_env && std::strcmp(tile_env,"0")==0);
        const char* parallel_env=std::getenv("SE_VULKAN_PARALLEL_CASCADES");world.parallel_cascades=parallel_env?std::strcmp(parallel_env,"1")==0:std::thread::hardware_concurrency()>=4;
        const char* spots_env=std::getenv("SE_VULKAN_PARALLEL_SPOTS");world.parallel_spots=spots_env?std::strcmp(spots_env,"1")==0:std::thread::hardware_concurrency()>=4;
        const char* pass_env=std::getenv("SE_VULKAN_PARALLEL_PASS");pass_scene.scene.set_parallel(pass_env?std::strcmp(pass_env,"1")==0:std::thread::hardware_concurrency()>=4);
        const char* cell_emit_env=std::getenv("SE_VULKAN_DEFERRED_CELL_EMISSION");deferred_cell_emission=!cell_emit_env||std::strcmp(cell_emit_env,"0")!=0;async_cell_emission=env_flag("SE_VULKAN_ASYNC_CELL_EMISSION",true);
        const char* selection_env=std::getenv("SE_VULKAN_PARALLEL_SELECTION");pass_scene.scene.parallel_selection=!selection_env||std::strcmp(selection_env,"0")!=0;
        pass_scene.scene.lod_dedupe=env_flag("SE_VULKAN_PASS_LOD_DEDUPE",false);
        pass_scene.scene.view_cache=env_flag("SE_VULKAN_PASS_VIEW_CACHE",true);
        pass_scene.scene.batch_cache=env_flag("SE_VULKAN_PASS_BATCH_CACHE",false);
        const char* packing_env=std::getenv("SE_VULKAN_ASYNC_PASS_PACKING");pass_scene.scene.set_async_packing(packing_env?std::strcmp(packing_env,"0")!=0:std::thread::hardware_concurrency()>=4);
        // The worker holds api_mutex while recording, so record_running identifies its joins.
        if(pipeline_census)pass_scene.scene.on_blocked=[this](double us){int lane=record_running?1:0;++packing_blocked[lane];packing_blocked_us[lane]+=uint64_t(us);
#if defined(_WIN32)
            if(!lane){void* frames[12]{};USHORT count=CaptureStackBackTrace(0,12,frames,nullptr);for(USHORT i=0;i<count;++i){auto& site=packing_wait_sites[frames[i]];++site.first;site.second+=uint64_t(us);}}
#endif
        };
        const char* upload_env=std::getenv("SE_VULKAN_PARALLEL_UPLOAD");world.parallel_upload=upload_env?std::strcmp(upload_env,"1")==0:std::thread::hardware_concurrency()>=4;
        const char* queue_env=std::getenv("SE_VULKAN_PARALLEL_QUEUE");world.parallel_queue=queue_env?std::strcmp(queue_env,"1")==0:std::thread::hardware_concurrency()>=4;
        const char* arena_env=std::getenv("SE_VULKAN_GEOMETRY_ARENA");world.geometry_arena_requested=arena_env && std::strcmp(arena_env,"1")==0;
        if (info.platform > 2 || (info.platform == 1 && !info.window) || (info.platform == 2 && (!info.create_surface || !info.get_instance_proc_addr)))
            throw std::runtime_error("invalid platform window/surface callback");
        load_loader(info.get_instance_proc_addr);
        validation = info.enable_validation && layer_available("VK_LAYER_KHRONOS_validation");
        reflex.validation_host_gate(validation);
        std::vector<const char*> extensions;
        for (uint32_t i = 0; i < info.instance_extension_count; ++i) {
            if (!info.instance_extensions || !info.instance_extensions[i]) throw std::runtime_error("invalid instance extension list");
            extensions.push_back(info.instance_extensions[i]);
        }
        if (info.platform == 1) {
#if defined(_WIN32)
            extensions.push_back(VK_KHR_SURFACE_EXTENSION_NAME); extensions.push_back(VK_KHR_WIN32_SURFACE_EXTENSION_NAME);
#else
            throw std::runtime_error("Win32 presentation unavailable on this platform");
#endif
        }
        const char* marker_env=std::getenv("SE_VULKAN_PROFILE_MARKERS");profile_markers=marker_env && std::strcmp(marker_env,"1")==0;
        if(const char* world_queue=std::getenv("SE_VULKAN_DEFERRED_WORLD_QUEUE");world_queue&&std::strcmp(world_queue,"1")==0)deferred_world_queue=true;
        record_stage.place("SE_VULKAN_STAGE_CPU",default_thread_cpu(3));record_stage.raise(sevk_jobs::stage_os_priority());
        if(const char* recipes=std::getenv("SE_VULKAN_PARALLEL_RECIPES");recipes&&std::strcmp(recipes,"0")==0)parallel_recipes=false;
        if(const char* cell_publish=std::getenv("SE_VULKAN_DEFERRED_CELL_PUBLISH");cell_publish&&std::strcmp(cell_publish,"1")==0)deferred_cell_publish=true;
        if(const char* pass_spots=std::getenv("SE_VULKAN_PARALLEL_PASS_SPOTS");pass_spots&&std::strcmp(pass_spots,"0")==0)parallel_pass_spots=false;
        if(const char* reuse=std::getenv("SE_VULKAN_OFFSCREEN_REUSE");reuse&&std::strcmp(reuse,"0")==0)offscreen_reuse=false;
        if(const char* motion=std::getenv("SE_VULKAN_MOTION_ON_DEMAND");motion&&std::strcmp(motion,"0")==0)motion_on_demand=false;
        if(const char* laps=std::getenv("SE_VULKAN_RECORD_TIMING");laps&&*laps&&std::strcmp(laps,"0")!=0){record_laps.enabled=true;record_laps.path=laps;}
        const char* validation_cache_env=std::getenv("SE_VULKAN_TEXTURE_VALIDATION_CACHE");world.texture_validation_cache=!validation_cache_env || std::strcmp(validation_cache_env,"0")!=0;
        if (validation || profile_markers) extensions.push_back(VK_EXT_DEBUG_UTILS_EXTENSION_NAME);
        uint32_t instance_extension_count=0;vkEnumerateInstanceExtensionProperties(nullptr,&instance_extension_count,nullptr);
        std::vector<VkExtensionProperties> instance_extensions(instance_extension_count);
        if(instance_extension_count)vkEnumerateInstanceExtensionProperties(nullptr,&instance_extension_count,instance_extensions.data());
        bool surface_capabilities2=false;
        for(const auto& extension:instance_extensions) {
            if(info.platform!=0&&std::strcmp(extension.extensionName,VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME)==0)extensions.push_back(VK_EXT_SWAPCHAIN_COLOR_SPACE_EXTENSION_NAME);
#if defined(_WIN32)
            if(info.platform==1&&std::strcmp(extension.extensionName,VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME)==0){extensions.push_back(VK_KHR_GET_SURFACE_CAPABILITIES_2_EXTENSION_NAME);surface_capabilities2=true;}
#endif
        }
        ngx_add_instance_extensions(extensions, instance_extensions);
        std::sort(extensions.begin(), extensions.end(), [](const char* a, const char* b) { return std::strcmp(a, b) < 0; });
        extensions.erase(std::unique(extensions.begin(), extensions.end(), [](const char* a, const char* b) { return std::strcmp(a, b) == 0; }), extensions.end());
        instance = create_instance(extensions, validation, this, on_debug);
        if (validation) {
            VkDebugUtilsMessengerCreateInfoEXT create{ VK_STRUCTURE_TYPE_DEBUG_UTILS_MESSENGER_CREATE_INFO_EXT };
            create.messageSeverity = VK_DEBUG_UTILS_MESSAGE_SEVERITY_WARNING_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_SEVERITY_ERROR_BIT_EXT;
            create.messageType = VK_DEBUG_UTILS_MESSAGE_TYPE_VALIDATION_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_TYPE_GENERAL_BIT_EXT | VK_DEBUG_UTILS_MESSAGE_TYPE_PERFORMANCE_BIT_EXT;
            create.pfnUserCallback = on_debug; create.pUserData = this;
            check(vkCreateDebugUtilsMessengerEXT(instance, &create, nullptr, &debug), "create validation messenger");
        }
        if (info.platform == 1) {
#if defined(_WIN32)
            VkWin32SurfaceCreateInfoKHR create{ VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR };
            create.hinstance = GetModuleHandleW(nullptr); create.hwnd = static_cast<HWND>(info.window); native_window = info.window;
            check(vkCreateWin32SurfaceKHR(instance, &create, nullptr, &surface), "create HWND surface");
#endif
        } else if (info.platform == 2) {
            surface = reinterpret_cast<VkSurfaceKHR>(info.create_surface(instance, info.window, info.surface_user));
            if (!surface) throw std::runtime_error("SDL3 Vulkan surface callback failed");
        }
        uint32_t count = 0; check(vkEnumeratePhysicalDevices(instance, &count, nullptr), "enumerate GPU count");
        std::vector<VkPhysicalDevice> devices(count); check(vkEnumeratePhysicalDevices(instance, &count, devices.data()), "enumerate GPUs");
        std::vector<uint32_t> order;
        if (info.adapter_index < count) order.push_back(info.adapter_index);
        for (uint32_t i = 0; i < count; ++i) if (i != info.adapter_index) order.push_back(i);
        for (uint32_t index : order) {
            VkPhysicalDeviceProperties properties{}; vkGetPhysicalDeviceProperties(devices[index], &properties);
            uint32_t flags{}; if (properties.apiVersion < minimum_api || !features_supported(devices[index], flags)) continue;
            uint32_t queues = 0; vkGetPhysicalDeviceQueueFamilyProperties(devices[index], &queues, nullptr);
            std::vector<VkQueueFamilyProperties> families(queues); vkGetPhysicalDeviceQueueFamilyProperties(devices[index], &queues, families.data());
            for (uint32_t q = 0; q < queues; ++q) {
                VkBool32 present = VK_TRUE;
                if (surface) check(vkGetPhysicalDeviceSurfaceSupportKHR(devices[index], q, surface, &present), "query presentation queue");
                if ((families[q].queueFlags & VK_QUEUE_GRAPHICS_BIT) && present) { physical = devices[index]; queue_family = q; timestamp_bits=families[q].timestampValidBits; queue_family_queues=families[q].queueCount; break; }
            }
            // A present-capable family without graphics (async compute) for the decoupled present, so the driver's
            // present work does not queue behind the next frame on the graphics engine (C1).
            if (physical && surface) for (uint32_t q = 0; q < queues; ++q) {if(q==queue_family || (families[q].queueFlags & VK_QUEUE_GRAPHICS_BIT) || !(families[q].queueFlags & (VK_QUEUE_COMPUTE_BIT|VK_QUEUE_TRANSFER_BIT)))continue;
                VkBool32 present = VK_FALSE; if (vkGetPhysicalDeviceSurfaceSupportKHR(devices[index], q, surface, &present) == VK_SUCCESS && present) { present_family = q; break; }}
            if (physical) { stats.api_version = properties.apiVersion; copy_text(stats.device_name, properties.deviceName); break; }
        }
        if (!physical) throw std::runtime_error("No Vulkan 1.4 graphics/presentation device with dynamic rendering, sync2, timeline, scalar layout, BC textures");
        VkPhysicalDeviceVulkan12Features opaque12{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES};
        VkPhysicalDeviceVulkan11Features opaque11{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES,&opaque12};
        VkPhysicalDeviceFeatures2 optional{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&opaque11};vkGetPhysicalDeviceFeatures2(physical,&optional);
        VkPhysicalDeviceProperties indirect_properties{};vkGetPhysicalDeviceProperties(physical,&indirect_properties);
        uint32_t queue_count=0;vkGetPhysicalDeviceQueueFamilyProperties(physical,&queue_count,nullptr);
        std::vector<VkQueueFamilyProperties> opaque_queues(queue_count);vkGetPhysicalDeviceQueueFamilyProperties(physical,&queue_count,opaque_queues.data());
        opaque_caps.available_features=(optional.features.multiDrawIndirect?SEVK_OPAQUE_MULTI_DRAW:0)
            |(opaque12.drawIndirectCount?SEVK_OPAQUE_INDIRECT_COUNT:0)
            |(optional.features.drawIndirectFirstInstance?SEVK_OPAQUE_FIRST_INSTANCE:0)
            |(opaque11.shaderDrawParameters?SEVK_OPAQUE_DRAW_PARAMETERS:0)
            |(optional.features.shaderFloat64?SEVK_OPAQUE_FLOAT64:0)
            |(opaque12.runtimeDescriptorArray?SEVK_OPAQUE_RUNTIME_ARRAY:0)
            |(opaque12.shaderSampledImageArrayNonUniformIndexing?SEVK_OPAQUE_NONUNIFORM_TEXTURE:0)
            |((opaque_queues[queue_family].queueFlags&VK_QUEUE_COMPUTE_BIT)?SEVK_OPAQUE_COMPUTE_QUEUE:0);
        const auto& ol=indirect_properties.limits;
        opaque_caps.max_draw_count=ol.maxDrawIndirectCount;opaque_caps.max_storage_range=ol.maxStorageBufferRange;
        opaque_caps.max_stage_storage=ol.maxPerStageDescriptorStorageBuffers;opaque_caps.max_set_storage=ol.maxDescriptorSetStorageBuffers;
        opaque_caps.max_stage_textures=ol.maxPerStageDescriptorSampledImages;opaque_caps.max_set_textures=ol.maxDescriptorSetSampledImages;
        opaque_caps.max_group_invocations=ol.maxComputeWorkGroupInvocations;opaque_caps.max_group_x=ol.maxComputeWorkGroupSize[0];
        opaque_caps.max_stage_resources=ol.maxPerStageResources;
        const char* opaque_env=std::getenv("SE_VULKAN_GPU_OPAQUE");opaque_caps.requested=opaque_env&&std::strcmp(opaque_env,"1")==0;
        gpu_opaque::admit(opaque_caps);opaque_range=gpu_opaque::binding_range(opaque_caps.max_storage_range);
        opaque_variable_textures=opaque_caps.enabled&&opaque12.descriptorBindingVariableDescriptorCount;opaque_caps.texture_capacity=gpu_opaque::texture_capacity(opaque_caps,opaque_variable_textures);
        world.indirect_supported=optional.features.multiDrawIndirect && optional.features.drawIndirectFirstInstance;
        world.indirect_limit=indirect_properties.limits.maxDrawIndirectCount;
        const char* indirect_env=std::getenv("SE_VULKAN_WORLD_INDIRECT");world.indirect_requested=indirect_env && std::strcmp(indirect_env,"1")==0;
        // Bindless voxels are the default: SE_VULKAN_VOXEL_BINDLESS=0 keeps the per-draw path (or the indexed prototype with
        // SE_VULKAN_VOXEL_INDEXED=1); SE_VULKAN_VOXEL_INDEXED=0 turns every voxel twin off. Managed reads the same rule.
        {const char* voxel_env=std::getenv("SE_VULKAN_VOXEL_INDEXED");const char* resident_env=std::getenv("SE_VULKAN_VOXEL_BINDLESS");
         const bool indexed_off=voxel_env&&std::strcmp(voxel_env,"0")==0;world.voxel_resident_requested=!indexed_off&&!(resident_env&&std::strcmp(resident_env,"0")==0);
         world.voxel_indexed_requested=world.voxel_resident_requested||(voxel_env&&std::strcmp(voxel_env,"1")==0);}
        VkPhysicalDeviceVulkan13Features f13{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES }; f13.dynamicRendering = VK_TRUE; f13.synchronization2 = VK_TRUE; f13.shaderDemoteToHelperInvocation=VK_TRUE;
        {VkPhysicalDeviceVulkan13Features supported{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES};VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&supported};vkGetPhysicalDeviceFeatures2(physical,&query);f13.maintenance4=supported.maintenance4;interface_widening=supported.maintenance4!=0;}
        VkPhysicalDeviceVulkan12Features f12{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES, &f13 }; f12.timelineSemaphore = VK_TRUE; f12.scalarBlockLayout = VK_TRUE;
        VkPhysicalDeviceVulkan11Features f11{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_FEATURES,&f12};
        VkPhysicalDeviceFeatures2 features{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &f11 }; features.features.robustBufferAccess=env_flag("SE_VULKAN_ROBUST_BUFFER",true)?VK_TRUE:VK_FALSE;features.features.depthClamp=VK_TRUE;features.features.independentBlend=VK_TRUE; features.features.textureCompressionBC = VK_TRUE; features.features.geometryShader=VK_TRUE; features.features.shaderStorageImageExtendedFormats=VK_TRUE;
        // Tenant storage images are typed Unknown so DX11-compatible UAV formats bind (tenant.inc).
        tenant.without_format=optional.features.shaderStorageImageReadWithoutFormat && optional.features.shaderStorageImageWriteWithoutFormat;
        features.features.shaderStorageImageReadWithoutFormat=features.features.shaderStorageImageWriteWithoutFormat=tenant.without_format?VK_TRUE:VK_FALSE;
        if(opaque_caps.enabled){features.features.shaderFloat64=VK_TRUE;f11.shaderDrawParameters=VK_TRUE;
            f12.drawIndirectCount=VK_TRUE;f12.runtimeDescriptorArray=VK_TRUE;f12.shaderSampledImageArrayNonUniformIndexing=VK_TRUE;f12.descriptorBindingVariableDescriptorCount=opaque_variable_textures?VK_TRUE:VK_FALSE;}
        {VkPhysicalDeviceVulkan13Properties p13{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_PROPERTIES};VkPhysicalDeviceVulkan11Properties p11{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_1_PROPERTIES,&p13};
         VkPhysicalDeviceProperties2 props{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,&p11};vkGetPhysicalDeviceProperties2(physical,&props);
         VkPhysicalDeviceVulkan13Features s13{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES};VkPhysicalDeviceVulkan12Features s12{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,&s13};
         VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&s12};vkGetPhysicalDeviceFeatures2(physical,&query);
         const VkSubgroupFeatureFlags ops=VK_SUBGROUP_FEATURE_BASIC_BIT|VK_SUBGROUP_FEATURE_VOTE_BIT|VK_SUBGROUP_FEATURE_BALLOT_BIT|VK_SUBGROUP_FEATURE_ARITHMETIC_BIT;
         world_arena_limit=world_capacity::arena_limit(p13.maxBufferSize);world_storage_range=props.properties.limits.maxStorageBufferRange;
         world.object_records.budget=world_arena_limit;for(auto& submission:world.submissions)submission.instances.budget=world_arena_limit;
         const uint32_t lo=p13.minSubgroupSize,hi=p13.maxSubgroupSize;
         if(env_flag("SE_VULKAN_WAVE_COMPUTE",false)&&(p11.subgroupSupportedStages&VK_SHADER_STAGE_COMPUTE_BIT)&&(p11.subgroupSupportedOperations&ops)==ops&&
            s13.subgroupSizeControl&&s13.computeFullSubgroups&&lo>=4&&hi<=64&&lo<=hi&&!(64%hi)){
             wave_compute.wave=true;wave_compute.min_size=lo;wave_compute.max_size=hi;f13.subgroupSizeControl=VK_TRUE;f13.computeFullSubgroups=VK_TRUE;
             if(s12.shaderFloat16){wave_compute.fp16=true;f12.shaderFloat16=VK_TRUE;}}
         std::fprintf(stderr,"Wave compute: %s (subgroup %u-%u, fp16 %s)\n",wave_compute.wave?"on":"off",p13.minSubgroupSize,p13.maxSubgroupSize,wave_compute.fp16?"on":"off");}
        float priority = 1; const float priorities[2]{1,1};
        features.features.multiDrawIndirect=world.indirect_supported;features.features.drawIndirectFirstInstance=world.indirect_supported;
        // The resident voxel twin indexes its material arrays by the draw's group (dynamically uniform per draw).
        // Its constants are a 128-entry uniform-buffer array (one 30,720-byte block per group), indexed the same way.
        {const auto& l=indirect_properties.limits;if(world.voxel_resident_requested&&!(world.indirect_supported&&optional.features.shaderSampledImageArrayDynamicIndexing&&optional.features.shaderUniformBufferArrayDynamicIndexing&&
            l.maxPerStageDescriptorUniformBuffers>=128+16&&l.maxDescriptorSetUniformBuffers>=128+16&&l.maxPerStageDescriptorSampledImages>=3*128+32&&l.maxUniformBufferRange>=30720))world.voxel_resident_requested=false;}
        world.voxel_shadow_requested=world.voxel_resident_requested&&env_flag("SE_VULKAN_VOXEL_SHADOW_RESIDENT",true);
        if(world.voxel_resident_requested){features.features.shaderSampledImageArrayDynamicIndexing=VK_TRUE;features.features.shaderUniformBufferArrayDynamicIndexing=VK_TRUE;}
        if(optional.features.pipelineStatisticsQuery&&std::getenv("SE_VULKAN_GPU_PASS_TIMING")){features.features.pipelineStatisticsQuery=VK_TRUE;pipeline_statistics=true;}
        if(optional.features.samplerAnisotropy){features.features.samplerAnisotropy=VK_TRUE;anisotropy_limit=indirect_properties.limits.maxSamplerAnisotropy;}
        shadow_depth_bias_clamp=optional.features.depthBiasClamp;features.features.depthBiasClamp=shadow_depth_bias_clamp;
        if(!(decoupled_present_enabled&&surface&&present_family_split))present_family=UINT32_MAX;
        VkDeviceQueueCreateInfo q{ VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO }; q.queueFamilyIndex = queue_family; q.queueCount = (decoupled_present_enabled&&surface&&present_family==UINT32_MAX&&queue_family_queues>=2)?2u:1u; q.pQueuePriorities = q.queueCount==2?priorities:&priority;
        std::array<VkDeviceQueueCreateInfo,2> queue_infos{q,q};uint32_t queue_info_count=1;if(present_family!=UINT32_MAX){queue_infos[1].queueFamilyIndex=present_family;queue_infos[1].queueCount=1;queue_infos[1].pQueuePriorities=&priority;queue_info_count=2;}
        std::vector<VkExtensionProperties> available;
        if(vkEnumerateDeviceExtensionProperties){uint32_t available_count=0;if(vkEnumerateDeviceExtensionProperties(physical,nullptr,&available_count,nullptr)==VK_SUCCESS){available.resize(available_count);if(vkEnumerateDeviceExtensionProperties(physical,nullptr,&available_count,available.data())!=VK_SUCCESS)available.clear();else available.resize(available_count);}}
        auto has=[&](const char* name){for(auto& e:available)if(std::strcmp(e.extensionName,name)==0)return true;return false;};
        std::vector<const char*> device_extensions;if(surface)device_extensions.push_back(VK_KHR_SWAPCHAIN_EXTENSION_NAME);
#if defined(_WIN32)
        steam_mutable_swapchain = surface && GetModuleHandleW(L"SteamOverlayVulkanLayer64.dll") &&
            has(VK_KHR_SWAPCHAIN_MUTABLE_FORMAT_EXTENSION_NAME);
        if (steam_mutable_swapchain) device_extensions.push_back(VK_KHR_SWAPCHAIN_MUTABLE_FORMAT_EXTENSION_NAME);
#endif
        VkPhysicalDevicePresentIdFeaturesKHR reflex_present_id{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PRESENT_ID_FEATURES_KHR};
        if(surface&&has(VK_NV_LOW_LATENCY_2_EXTENSION_NAME)&&has(VK_KHR_PRESENT_ID_EXTENSION_NAME)) {
            VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&reflex_present_id};
            vkGetPhysicalDeviceFeatures2(physical,&query);
        }
        const auto reflex_plan=sevk_reflex::device_plan(available,surface!=VK_NULL_HANDLE,f12.timelineSemaphore!=0,reflex_present_id.presentId!=0);
        reflex_version=reflex_plan.version;reflex_extension=reflex_plan.enabled;
        if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex device plan: revision=%u enabled=%u presentId=%u\n",reflex_version,reflex_extension?1u:0u,reflex_present_id.presentId);
        if(reflex_extension){device_extensions.push_back(VK_NV_LOW_LATENCY_2_EXTENSION_NAME);device_extensions.push_back(VK_KHR_PRESENT_ID_EXTENSION_NAME);}
        // The OS VRAM budget (rather than VMA's 80%-of-heap guess) for allocations that should stay inside it: see make_buffer.
        memory_budget_extension=has(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME);if(memory_budget_extension)device_extensions.push_back(VK_EXT_MEMORY_BUDGET_EXTENSION_NAME);
#if defined(_WIN32)
        exclusive_extension=surface&&surface_capabilities2&&has(VK_EXT_FULL_SCREEN_EXCLUSIVE_EXTENSION_NAME);if(exclusive_extension)device_extensions.push_back(VK_EXT_FULL_SCREEN_EXCLUSIVE_EXTENSION_NAME);
#endif
        VkPhysicalDeviceConditionalRenderingFeaturesEXT conditional{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_CONDITIONAL_RENDERING_FEATURES_EXT};
        if(opaque_caps.enabled&&has(VK_EXT_CONDITIONAL_RENDERING_EXTENSION_NAME)){VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&conditional};vkGetPhysicalDeviceFeatures2(physical,&query);opaque_conditional=conditional.conditionalRendering!=0;}
        if(opaque_conditional){conditional.inheritedConditionalRendering=VK_FALSE;device_extensions.push_back(VK_EXT_CONDITIONAL_RENDERING_EXTENSION_NAME);}
        void* chain=nullptr;
        VkPhysicalDeviceRobustness2FeaturesEXT nulls{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ROBUSTNESS_2_FEATURES_EXT};
        const char* robustness=has(VK_EXT_ROBUSTNESS_2_EXTENSION_NAME)?VK_EXT_ROBUSTNESS_2_EXTENSION_NAME:has("VK_KHR_robustness2")?"VK_KHR_robustness2":nullptr;
        if(robustness){VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&nulls};vkGetPhysicalDeviceFeatures2(physical,&query);
            null_descriptors=nulls.nullDescriptor!=0;nulls.robustBufferAccess2=nulls.robustImageAccess2=VK_FALSE;
            if(null_descriptors){device_extensions.push_back(robustness);nulls.pNext=chain;chain=&nulls;}}
        // Owner GBuffer pipelines add Target3 while stock pipelines keep three attachments.
        VkPhysicalDeviceDynamicRenderingUnusedAttachmentsFeaturesEXT unused_attachments{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_FEATURES_EXT};
        if(has(VK_EXT_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_EXTENSION_NAME)){VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&unused_attachments};vkGetPhysicalDeviceFeatures2(physical,&query);
            gbuffer_velocity_supported=unused_attachments.dynamicRenderingUnusedAttachments!=0;
            if(gbuffer_velocity_supported){device_extensions.push_back(VK_EXT_DYNAMIC_RENDERING_UNUSED_ATTACHMENTS_EXTENSION_NAME);unused_attachments.pNext=chain;chain=&unused_attachments;}}

        // GPU crash diagnostics (SE_VULKAN_GPU_DIAGNOSTICS=0 drops NV checkpoints and resource tracking; device fault
        // reporting stays). Every frame mark records a checkpoint while they are on.
        bool gpu_diagnostics=env_flag("SE_VULKAN_GPU_DIAGNOSTICS",true);
        gpu_checkpoints=gpu_diagnostics&&has(VK_NV_DEVICE_DIAGNOSTIC_CHECKPOINTS_EXTENSION_NAME);if(gpu_checkpoints)device_extensions.push_back(VK_NV_DEVICE_DIAGNOSTIC_CHECKPOINTS_EXTENSION_NAME);
        VkDeviceDiagnosticsConfigCreateInfoNV diagnostics{VK_STRUCTURE_TYPE_DEVICE_DIAGNOSTICS_CONFIG_CREATE_INFO_NV};diagnostics.flags=VK_DEVICE_DIAGNOSTICS_CONFIG_ENABLE_RESOURCE_TRACKING_BIT_NV;
        if(gpu_diagnostics&&has(VK_NV_DEVICE_DIAGNOSTICS_CONFIG_EXTENSION_NAME)){VkPhysicalDeviceDiagnosticsConfigFeaturesNV supported{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DIAGNOSTICS_CONFIG_FEATURES_NV};VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&supported};vkGetPhysicalDeviceFeatures2(physical,&query);
            if(supported.diagnosticsConfig){device_extensions.push_back(VK_NV_DEVICE_DIAGNOSTICS_CONFIG_EXTENSION_NAME);diagnostics.pNext=chain;chain=&diagnostics;}}
        VkPhysicalDeviceDiagnosticsConfigFeaturesNV diagnostics_feature{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DIAGNOSTICS_CONFIG_FEATURES_NV};
        if(chain==&diagnostics){diagnostics_feature.diagnosticsConfig=VK_TRUE;diagnostics_feature.pNext=chain;chain=&diagnostics_feature;}
        VkPhysicalDeviceFaultFeaturesEXT fault{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FAULT_FEATURES_EXT};
        if(has(VK_EXT_DEVICE_FAULT_EXTENSION_NAME)){VkPhysicalDeviceFaultFeaturesEXT supported{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FAULT_FEATURES_EXT};VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&supported};vkGetPhysicalDeviceFeatures2(physical,&query);
            if(supported.deviceFault){gpu_fault=true;fault.deviceFault=VK_TRUE;fault.deviceFaultVendorBinary=VK_FALSE;fault.pNext=chain;chain=&fault;device_extensions.push_back(VK_EXT_DEVICE_FAULT_EXTENSION_NAME);}}
        VkPhysicalDeviceRayQueryFeaturesKHR ray_query_feature{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_RAY_QUERY_FEATURES_KHR};
        VkPhysicalDeviceAccelerationStructureFeaturesKHR acceleration_feature{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ACCELERATION_STRUCTURE_FEATURES_KHR,&ray_query_feature};
        VkPhysicalDeviceVulkan12Features address_query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES,&acceleration_feature};
        bool ray_extensions=has(VK_KHR_ACCELERATION_STRUCTURE_EXTENSION_NAME)&&has(VK_KHR_RAY_QUERY_EXTENSION_NAME)&&has(VK_KHR_DEFERRED_HOST_OPERATIONS_EXTENSION_NAME);
        if(ray_extensions){VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&address_query};vkGetPhysicalDeviceFeatures2(physical,&query);
            if(ray_query_feature.rayQuery && acceleration_feature.accelerationStructure && address_query.bufferDeviceAddress && optional.features.shaderInt64){
                f12.bufferDeviceAddress=VK_TRUE;features.features.shaderInt64=VK_TRUE;ray_query_feature.rayQuery=VK_TRUE;acceleration_feature.accelerationStructure=VK_TRUE;
                ray_query_feature.pNext=chain;acceleration_feature.pNext=&ray_query_feature;chain=&acceleration_feature;ray.supported=true;
                device_extensions.push_back(VK_KHR_ACCELERATION_STRUCTURE_EXTENSION_NAME);device_extensions.push_back(VK_KHR_RAY_QUERY_EXTENSION_NAME);device_extensions.push_back(VK_KHR_DEFERRED_HOST_OPERATIONS_EXTENSION_NAME);
                VkPhysicalDeviceAccelerationStructurePropertiesKHR limits{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ACCELERATION_STRUCTURE_PROPERTIES_KHR};VkPhysicalDeviceProperties2 properties{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,&limits};vkGetPhysicalDeviceProperties2(physical,&properties);
                ray.max_primitives=limits.maxPrimitiveCount<2000000ull?uint32_t(limits.maxPrimitiveCount):2000000u;ray.max_instances=limits.maxInstanceCount<8192ull?uint32_t(limits.maxInstanceCount):8192u;
                ray.scratch_alignment=std::max(1u,limits.minAccelerationStructureScratchOffsetAlignment);
                VkFormatProperties hdr{};vkGetPhysicalDeviceFormatProperties(physical,VK_FORMAT_R16G16B16A16_SFLOAT,&hdr);ray.hdr_storage=(hdr.optimalTilingFeatures&VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT)!=0;
                VkFormatProperties visibility{};vkGetPhysicalDeviceFormatProperties(physical,VK_FORMAT_R8_UNORM,&visibility);ray.visibility_storage=(visibility.optimalTilingFeatures&VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT)!=0;}}
        // Variable-rate voxel shading (shading_rate.inc): pipeline and attachment rates, a storable R8_UINT rate image, and a
        // 16x16 (or nearest supported) texel. The feature is enabled whenever supported so every world pipeline carries one
        // flag set; SE_VULKAN_SHADING_RATE=1 attaches the rate image.
        VkPhysicalDeviceFragmentShadingRateFeaturesKHR shading_rate_feature{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FRAGMENT_SHADING_RATE_FEATURES_KHR};
        if(has(VK_KHR_FRAGMENT_SHADING_RATE_EXTENSION_NAME)&&env_flag("SE_VULKAN_SHADING_RATE_DEVICE",true)){VkPhysicalDeviceFeatures2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2,&shading_rate_feature};vkGetPhysicalDeviceFeatures2(physical,&query);
            VkPhysicalDeviceFragmentShadingRatePropertiesKHR rate_limits{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FRAGMENT_SHADING_RATE_PROPERTIES_KHR};VkPhysicalDeviceProperties2 properties{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,&rate_limits};vkGetPhysicalDeviceProperties2(physical,&properties);
            VkFormatProperties rate_format{};vkGetPhysicalDeviceFormatProperties(physical,VK_FORMAT_R8_UINT,&rate_format);
            const uint32_t lo=std::max(rate_limits.minFragmentShadingRateAttachmentTexelSize.width,rate_limits.minFragmentShadingRateAttachmentTexelSize.height),hi=std::min(rate_limits.maxFragmentShadingRateAttachmentTexelSize.width,rate_limits.maxFragmentShadingRateAttachmentTexelSize.height);
            const uint32_t texel=std::clamp(16u,lo,std::max(lo,hi));
            if(shading_rate_feature.pipelineFragmentShadingRate&&shading_rate_feature.attachmentFragmentShadingRate&&lo&&lo<=hi&&texel<=16&&(rate_format.optimalTilingFeatures&VK_FORMAT_FEATURE_FRAGMENT_SHADING_RATE_ATTACHMENT_BIT_KHR)&&(rate_format.optimalTilingFeatures&VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT)){
                shading_rate.supported=true;shading_rate.texel=texel;shading_rate.enabled=env_flag("SE_VULKAN_SHADING_RATE",false);
                if(const char* t=std::getenv("SE_VULKAN_SHADING_RATE_THRESHOLD")){float v=float(std::atof(t));if(v>0&&v<1)shading_rate.threshold=v;}
                shading_rate_feature.pipelineFragmentShadingRate=VK_TRUE;shading_rate_feature.attachmentFragmentShadingRate=VK_TRUE;shading_rate_feature.primitiveFragmentShadingRate=VK_FALSE;
                shading_rate_feature.pNext=chain;chain=&shading_rate_feature;device_extensions.push_back(VK_KHR_FRAGMENT_SHADING_RATE_EXTENSION_NAME);}}
        if(reflex_extension){reflex_present_id.pNext=chain;chain=&reflex_present_id;}
        if(opaque_conditional){conditional.pNext=chain;chain=&conditional;}f13.pNext=chain;
        ngx_add_device_extensions(device_extensions, available, f12);
        VkDeviceCreateInfo create{ VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, &features }; create.queueCreateInfoCount = queue_info_count; create.pQueueCreateInfos = queue_infos.data();
        create.enabledExtensionCount=uint32_t(device_extensions.size());create.ppEnabledExtensionNames=device_extensions.empty()?nullptr:device_extensions.data();
        check(vkCreateDevice(physical, &create, nullptr, &device), "create Vulkan device"); volkLoadDevice(device); vkGetDeviceQueue(device, queue_family, 0, &queue); if(present_family!=UINT32_MAX)vkGetDeviceQueue(device, present_family, 0, &present_queue);else if(q.queueCount==2)vkGetDeviceQueue(device, queue_family, 1, &present_queue);
#if defined(_WIN32)
        if(exclusive_extension && !vkAcquireFullScreenExclusiveModeEXT)exclusive_extension=false;
#endif
        if(gpu_checkpoints && !vkCmdSetCheckpointNV)gpu_checkpoints=false;if(gpu_fault && !vkGetDeviceFaultInfoEXT)gpu_fault=false;
        if(ray.supported && (!vkCreateAccelerationStructureKHR || !vkCmdBuildAccelerationStructuresKHR || !vkGetAccelerationStructureBuildSizesKHR || !vkGetAccelerationStructureDeviceAddressKHR || !vkGetBufferDeviceAddress))ray.supported=false;
        VmaVulkanFunctions functions{}; functions.vkGetInstanceProcAddr = vkGetInstanceProcAddr; functions.vkGetDeviceProcAddr = vkGetDeviceProcAddr;
        VmaAllocatorCreateInfo vma{}; vma.physicalDevice = physical; vma.device = device; vma.instance = instance;
        vma.vulkanApiVersion = minimum_api; vma.pVulkanFunctions = &functions;
        if(ray.supported)vma.flags|=VMA_ALLOCATOR_CREATE_BUFFER_DEVICE_ADDRESS_BIT;
        if(memory_budget_extension)vma.flags|=VMA_ALLOCATOR_CREATE_EXT_MEMORY_BUDGET_BIT;
        check(vmaCreateAllocator(&vma, &allocator), "create Vulkan 1.4 memory allocator");
        VkSemaphoreTypeCreateInfo type{ VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO }; type.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
        VkSemaphoreCreateInfo semaphore{ VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO, &type }; check(vkCreateSemaphore(device, &semaphore, nullptr, &timeline), "create timeline");
        VkCommandPoolCreateInfo pool{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO }; pool.queueFamilyIndex = queue_family; pool.flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT;
        check(vkCreateCommandPool(device, &pool, nullptr, &upload_pool), "create upload pool");
        init_descriptors(); init_slots(); init_pipeline_cache(); init_shadows();
        if(timestamp_bits){VkPhysicalDeviceProperties properties{};vkGetPhysicalDeviceProperties(physical,&properties);timestamp_period=properties.limits.timestampPeriod;
            VkQueryPoolCreateInfo qp{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO};qp.queryType=VK_QUERY_TYPE_TIMESTAMP;qp.queryCount=4;check(vkCreateQueryPool(device,&qp,nullptr,&timing_pool),"create world timing queries");resolution_stats.timing_supported=1;
            if(const char* path=std::getenv("SE_VULKAN_GPU_PASS_TIMING");path&&*path&&std::strcmp(path,"0")!=0){gpu_pass.path=path;qp.queryCount=2*GpuPassTiming::capacity;check(vkCreateQueryPool(device,&qp,nullptr,&gpu_pass.pool),"create pass timing queries");
                if(pipeline_statistics){VkQueryPoolCreateInfo sp{VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO};sp.queryType=VK_QUERY_TYPE_PIPELINE_STATISTICS;sp.queryCount=2;
                    sp.pipelineStatistics=VK_QUERY_PIPELINE_STATISTIC_VERTEX_SHADER_INVOCATIONS_BIT|VK_QUERY_PIPELINE_STATISTIC_CLIPPING_PRIMITIVES_BIT|VK_QUERY_PIPELINE_STATISTIC_FRAGMENT_SHADER_INVOCATIONS_BIT;
                    check(vkCreateQueryPool(device,&sp,nullptr,&gpu_pass.stats),"create pass statistics queries");}}}
        resize(info.width, info.height, info.vsync != 0);
        const uint32_t white = 0xffffffff; upload_texture(0, 1, 1, 0, false, &white, sizeof(white), true);
        stats.size = sizeof(stats); stats.abi_version = SEVK_ABI_VERSION; stats.validation_enabled = validation;
    }
    void apply_material_sampler(VkSamplerCreateInfo& sample) {
        sample.anisotropyEnable = VK_FALSE; sample.maxAnisotropy = 1.f;
        uint32_t samples = anisotropy_samples==4||anisotropy_samples==8||anisotropy_samples==16 ? anisotropy_samples : 1u;
        if (samples>=2 && anisotropy_limit>=2.f) { sample.anisotropyEnable = VK_TRUE; sample.maxAnisotropy = std::min(float(samples), anisotropy_limit); }
        sample.mipLodBias = mip_bias;
    }
    void set_anisotropy(uint32_t samples) {
        if (recording) throw std::runtime_error("anisotropy cannot change during recording");
        uint32_t normalized = samples==4||samples==8||samples==16 ? samples : 1u;
        if (normalized==anisotropy_samples) return;
        anisotropy_samples = normalized;
        replace_material_sampler();
    }
    // Temporal upscalers (DLSS, FSR, registered ones) need textures sampled at display-resolution mips: bias by
    // log2(render/display) while one renders below output size, as the SDK guides prescribe. Coarse voxel shading
    // doubles the derivatives, which costs the mip this bias restores, so it pauses for those frames.
    void update_mip_bias() {
        const float fraction = upscaler_fraction().value_or(1.f);
        shading_rate.upscaled = fraction < 1.f;
        float bias = shading_rate.upscaled ? std::log2(fraction) : 0.f;
        if (bias == mip_bias) return;
        mip_bias = bias;
        replace_material_sampler();
    }
    void replace_material_sampler() {
        if (!sampler) return;
        join_present(false); check(vkDeviceWaitIdle(device), "wait before material sampler replacement");
        VkSamplerCreateInfo sample{ VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO }; sample.magFilter = VK_FILTER_LINEAR; sample.minFilter = VK_FILTER_LINEAR;
        sample.mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR; sample.addressModeU = sample.addressModeV = sample.addressModeW = VK_SAMPLER_ADDRESS_MODE_REPEAT;
        sample.maxLod = VK_LOD_CLAMP_NONE; apply_material_sampler(sample);
        VkSampler next{}; check(vkCreateSampler(device, &sample, nullptr, &next), "replace texture sampler");
        VkSampler previous = sampler; sampler = next;
        for (auto& item : textures) if (item.second.descriptor) {
            VkDescriptorImageInfo info{sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
            VkWriteDescriptorSet write{ VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET }; write.dstSet = item.second.descriptor; write.dstBinding = 1;
            write.descriptorCount = 1; write.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER; write.pImageInfo = &info;
            vkUpdateDescriptorSets(device, 1, &write, 0, nullptr);
        }
        for (auto& slot : world.slots) { release_cached_materials(slot); slot.probe_materials.clear(); }
        if (opaque_reference.initialized) for (auto& slot : opaque_reference.slots) if (slot.set) {
            VkDescriptorImageInfo info{sampler, VK_NULL_HANDLE, VK_IMAGE_LAYOUT_UNDEFINED};
            VkWriteDescriptorSet write{ VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET }; write.dstSet = slot.set; write.dstBinding = 13;
            write.descriptorCount = 1; write.descriptorType = VK_DESCRIPTOR_TYPE_SAMPLER; write.pImageInfo = &info;
            vkUpdateDescriptorSets(device, 1, &write, 0, nullptr);
        }
        vkDestroySampler(device, previous, nullptr);
    }
    void init_descriptors() {
        VkDescriptorSetLayoutBinding frame{}; frame.binding = 0; frame.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;
        frame.descriptorCount = 1; frame.stageFlags = VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT;
        VkDescriptorSetLayoutCreateInfo layout{ VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO }; layout.bindingCount = 1; layout.pBindings = &frame;
        check(vkCreateDescriptorSetLayout(device, &layout, nullptr, &frame_layout), "create frame layout");
        std::array<VkDescriptorSetLayoutBinding, 5> texture{};
        texture[0] = { 0, VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr };
        texture[1] = { 1, VK_DESCRIPTOR_TYPE_SAMPLER, 1, VK_SHADER_STAGE_FRAGMENT_BIT, nullptr };
        for (uint32_t i = 2; i < 5; ++i) texture[i] = { i,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr };
        layout.bindingCount = 5; layout.pBindings = texture.data();
        check(vkCreateDescriptorSetLayout(device, &layout, nullptr, &texture_layout), "create texture layout");
        std::array<VkDescriptorPoolSize, 3> sizes{ VkDescriptorPoolSize{ VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 2 },
            VkDescriptorPoolSize{ VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 131072 }, VkDescriptorPoolSize{ VK_DESCRIPTOR_TYPE_SAMPLER, 32768 } };
        VkDescriptorPoolCreateInfo pool{ VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO }; pool.flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT;
        pool.maxSets = 32770; pool.poolSizeCount = static_cast<uint32_t>(sizes.size()); pool.pPoolSizes = sizes.data();
        check(vkCreateDescriptorPool(device, &pool, nullptr, &descriptors), "create resource descriptors");
        std::array<VkDescriptorSetLayoutBinding,2> shadow_bindings{ VkDescriptorSetLayoutBinding{0,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,4,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr},
            VkDescriptorSetLayoutBinding{1,VK_DESCRIPTOR_TYPE_SAMPLER,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr} };
        layout.bindingCount=2; layout.pBindings=shadow_bindings.data();
        check(vkCreateDescriptorSetLayout(device,&layout,nullptr,&shadow_layout),"create shadow layout");
        std::array<VkDescriptorSetLayout, 3> layouts{ frame_layout, texture_layout,shadow_layout };
        VkPushConstantRange push{ VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(MeshPush) };
        VkPipelineLayoutCreateInfo pipeline{ VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO }; pipeline.setLayoutCount = 3; pipeline.pSetLayouts = layouts.data();
        pipeline.pushConstantRangeCount = 1; pipeline.pPushConstantRanges = &push;
        check(vkCreatePipelineLayout(device, &pipeline, nullptr, &pipeline_layout), "create pipeline layout");
        VkSamplerCreateInfo sample{ VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO }; sample.magFilter = VK_FILTER_LINEAR; sample.minFilter = VK_FILTER_LINEAR;
        sample.mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR; sample.addressModeU = sample.addressModeV = sample.addressModeW = VK_SAMPLER_ADDRESS_MODE_REPEAT;
        sample.maxLod = VK_LOD_CLAMP_NONE; apply_material_sampler(sample);
        check(vkCreateSampler(device, &sample, nullptr, &sampler), "create texture sampler");
        sample.anisotropyEnable = VK_FALSE; sample.maxAnisotropy = 1.f; sample.mipLodBias = 0.f;
        sample.addressModeU = sample.addressModeV = sample.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        check(vkCreateSampler(device, &sample, nullptr, &sprite_sampler), "create stock linear clamp sprite sampler");
    }
    VkSampler standard_sampler(uint32_t binding) const {
        // Common.hlsli / MySamplerStateManager.StandardSamplers: only
        // TextureSampler wraps and uses the user's anisotropy setting.
        if(binding==259)return sampler;
        if(binding==256 || binding==258)return sprite_sampler;
        if(binding==257 && post.point)return post.point;
        if(binding==271)return shadow_sampler;
        throw std::runtime_error("unsupported stock sampler binding");
    }
    void init_slots() {
        for (auto& slot : slots) {
            VkCommandPoolCreateInfo pool{ VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO }; pool.queueFamilyIndex = queue_family; pool.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
            check(vkCreateCommandPool(device, &pool, nullptr, &slot.pool), "create frame pool");
            VkCommandBufferAllocateInfo command{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO }; command.commandPool = slot.pool;
            command.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY; command.commandBufferCount = 1;
            check(vkAllocateCommandBuffers(device, &command, &slot.command), "create frame command"); check(vkAllocateCommandBuffers(device, &command, &slot.head), "create frame head command");
            VkSemaphoreCreateInfo semaphore{ VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO }; check(vkCreateSemaphore(device, &semaphore, nullptr, &slot.acquired), "create acquisition semaphore");
            slot.uniform = make_buffer(sizeof(NativeFrame), VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, true);
            slot.descriptor = allocate_set(frame_layout);
            VkDescriptorBufferInfo buffer{ slot.uniform.handle, 0, sizeof(NativeFrame) };
            VkWriteDescriptorSet write{ VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET }; write.dstSet = slot.descriptor; write.dstBinding = 0;
            write.descriptorCount = 1; write.descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER; write.pBufferInfo = &buffer;
            vkUpdateDescriptorSets(device, 1, &write, 0, nullptr);
        }
    }
    void init_pipeline_cache() {
        std::vector<char> data;
        if (!cache_directory.empty()) {
            std::ifstream input(std::filesystem::path(cache_directory) / "pipeline-v1.cache", std::ios::binary | std::ios::ate);
            if (input && input.tellg() > 0 && input.tellg() < 64 * 1024 * 1024) {
                data.resize(static_cast<size_t>(input.tellg())); input.seekg(0); input.read(data.data(), data.size());
            }
        }
        // A cache is driver-owned binary data. Reject foreign/truncated headers
        // before handing any persisted bytes to the Vulkan driver.
        if(!data.empty()) {
            VkPhysicalDeviceProperties props{};vkGetPhysicalDeviceProperties(physical,&props);
            uint32_t header[4]{}; if(data.size()>=32) std::memcpy(header,data.data(),sizeof(header));
            if(data.size()<32 || header[0]!=32 || header[1]!=VK_PIPELINE_CACHE_HEADER_VERSION_ONE || header[2]!=props.vendorID || header[3]!=props.deviceID ||
                std::memcmp(data.data()+16,props.pipelineCacheUUID,VK_UUID_SIZE)!=0) data.clear();
        }
        VkPipelineCacheCreateInfo cache{ VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO }; cache.initialDataSize = data.size(); cache.pInitialData = data.data();
        VkResult result = vkCreatePipelineCache(device, &cache, nullptr, &pipeline_cache);
        if (result != VK_SUCCESS && !data.empty()) { cache.initialDataSize = 0; cache.pInitialData = nullptr; result = vkCreatePipelineCache(device, &cache, nullptr, &pipeline_cache); }
        check(result, "create pipeline cache");
    }
    VkShaderModule shader(const char* name) {
        auto path = std::filesystem::path(shader_directory) / (std::string(name) + ".spv");
        std::ifstream input(path, std::ios::binary | std::ios::ate);
        if (!input || input.tellg() < 20 || input.tellg() > 16 * 1024 * 1024 || input.tellg() % 4 != 0)
            throw std::runtime_error("Missing/invalid compiled shader: " + path.string());
        std::vector<uint32_t> words(static_cast<size_t>(input.tellg()) / 4); input.seekg(0); input.read(reinterpret_cast<char*>(words.data()), words.size() * 4);
        SpvReflectShaderModule reflected{};
        if (spvReflectCreateShaderModule(words.size() * 4, words.data(), &reflected) != SPV_REFLECT_RESULT_SUCCESS)
            throw std::runtime_error("Shader reflection failed: " + path.string());
        bool valid = true;
        for (uint32_t i = 0; i < reflected.descriptor_binding_count; ++i) {
            const auto& binding = reflected.descriptor_bindings[i];
            if (!((binding.set == 0 && binding.binding == 0 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER) ||
                (binding.set == 1 && binding.binding != 1 && binding.binding < 5 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE) ||
                (binding.set == 1 && binding.binding == 1 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER) ||
                (binding.set == 2 && binding.binding == 0 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE && binding.count == 4) ||
                (binding.set == 2 && binding.binding == 1 && binding.descriptor_type == SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER))) valid = false;
        }
        for (uint32_t i = 0; i < reflected.push_constant_block_count; ++i) if (reflected.push_constant_blocks[i].size > sizeof(MeshPush)) valid = false;
        spvReflectDestroyShaderModule(&reflected);
        if (!valid) throw std::runtime_error("Shader interface exceeds ABI layout: " + path.string());
        VkShaderModuleCreateInfo info{ VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO }; info.codeSize = words.size() * 4; info.pCode = words.data();
        VkShaderModule result{}; check(vkCreateShaderModule(device, &info, nullptr, &result), "create SPIR-V shader"); return result;
    }
    VkPipeline make_pipeline(bool mesh, bool additive, bool transparent = false, bool target_depth = true, VkFormat target_format = VK_FORMAT_UNDEFINED, bool skybox = false, bool shadow = false, bool no_depth_test = false, bool premultiplied = false, bool write_alpha = true, bool lines = false) {
        VkShaderModule vertex = shader(lines?"line_vs":shadow?"shadow_vs":(mesh ? "mesh_vs" : "sprite_vs")), fragment{};
        try {
            fragment = shader(lines?"line_ps":shadow?"shadow_ps":(mesh ? "mesh_ps" : "sprite_ps"));
            std::array<VkPipelineShaderStageCreateInfo, 2> stages{};
            stages[0] = { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_VERTEX_BIT, vertex, "main", nullptr };
            stages[1] = { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, nullptr, 0, VK_SHADER_STAGE_FRAGMENT_BIT, fragment, "main", nullptr };
            VkFormat render_format = target_format == VK_FORMAT_UNDEFINED ? color_format : target_format;
            bool hardware_linear=render_format==VK_FORMAT_R8G8B8A8_SRGB || render_format==VK_FORMAT_B8G8R8A8_SRGB || (hdr_active && render_format==VK_FORMAT_R16G16B16A16_SFLOAT);
            uint32_t encode_display=hardware_linear?0u:1u;
            VkSpecializationMapEntry encode_entry{0,0,sizeof(uint32_t)};
            VkSpecializationInfo encode_info{1,&encode_entry,sizeof(uint32_t),&encode_display};
            if(!shadow) stages[1].pSpecializationInfo=&encode_info;
            VkVertexInputBindingDescription binding{ 0, sizeof(SevkVertex), VK_VERTEX_INPUT_RATE_VERTEX };
            std::array<VkVertexInputAttributeDescription, 3> attributes{ VkVertexInputAttributeDescription{ 0,0,VK_FORMAT_R32G32B32_SFLOAT,0 },
                VkVertexInputAttributeDescription{ 1,0,VK_FORMAT_R32G32B32_SFLOAT,12 }, VkVertexInputAttributeDescription{ 2,0,VK_FORMAT_R32G32_SFLOAT,24 } };
            VkPipelineVertexInputStateCreateInfo input{ VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO };
            if (mesh) { input.vertexBindingDescriptionCount = 1; input.pVertexBindingDescriptions = &binding; input.vertexAttributeDescriptionCount = 3; input.pVertexAttributeDescriptions = attributes.data(); }
            VkVertexInputBindingDescription line_binding{ 0, sizeof(SevkLineVertex), VK_VERTEX_INPUT_RATE_VERTEX };
            std::array<VkVertexInputAttributeDescription, 2> line_attributes{ VkVertexInputAttributeDescription{ 0,0,VK_FORMAT_R32G32B32_SFLOAT,0 }, VkVertexInputAttributeDescription{ 1,0,VK_FORMAT_R8G8B8A8_UNORM,12 } };
            if (lines) { input.vertexBindingDescriptionCount = 1; input.pVertexBindingDescriptions = &line_binding; input.vertexAttributeDescriptionCount = 2; input.pVertexAttributeDescriptions = line_attributes.data(); }
            VkPipelineInputAssemblyStateCreateInfo assembly{ VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO }; assembly.topology = lines ? VK_PRIMITIVE_TOPOLOGY_LINE_LIST : VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
            VkPipelineViewportStateCreateInfo viewport{ VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO }; viewport.viewportCount = viewport.scissorCount = 1;
            VkPipelineRasterizationStateCreateInfo raster{ VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO }; raster.polygonMode = VK_POLYGON_MODE_FILL;
            raster.cullMode = VK_CULL_MODE_NONE; raster.frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE; raster.lineWidth = 1;
            raster.depthBiasEnable=shadow; raster.depthBiasConstantFactor=shadow?1.5f:0; raster.depthBiasSlopeFactor=shadow?2.f:0;
            VkPipelineMultisampleStateCreateInfo samples{ VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO }; samples.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
            VkPipelineDepthStencilStateCreateInfo depth_state{ VK_STRUCTURE_TYPE_PIPELINE_DEPTH_STENCIL_STATE_CREATE_INFO };
            depth_state.depthTestEnable = (mesh || lines) && !no_depth_test; depth_state.depthWriteEnable = mesh && !transparent && !skybox && !no_depth_test; depth_state.depthCompareOp = shadow?VK_COMPARE_OP_LESS_OR_EQUAL:VK_COMPARE_OP_GREATER_OR_EQUAL;
            VkPipelineColorBlendAttachmentState attachment{}; attachment.colorWriteMask = write_alpha ? 0xf : 0x7;
            if (!mesh || transparent) {
                attachment.blendEnable = VK_TRUE; attachment.srcColorBlendFactor = mesh || premultiplied?VK_BLEND_FACTOR_ONE:VK_BLEND_FACTOR_SRC_ALPHA;
                attachment.dstColorBlendFactor = additive ? VK_BLEND_FACTOR_ONE : VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA; attachment.colorBlendOp = VK_BLEND_OP_ADD;
                attachment.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE; attachment.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA; attachment.alphaBlendOp = VK_BLEND_OP_ADD;
            }
            VkPipelineColorBlendStateCreateInfo blend{ VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO }; blend.attachmentCount = shadow?0:1; blend.pAttachments = &attachment;
            std::array<VkDynamicState, 2> dynamics{ VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR };
            VkPipelineDynamicStateCreateInfo dynamic{ VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO }; dynamic.dynamicStateCount = 2; dynamic.pDynamicStates = dynamics.data();
            VkPipelineRenderingCreateInfo rendering{ VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO }; rendering.colorAttachmentCount = shadow?0:1; rendering.pColorAttachmentFormats = &render_format;
            rendering.depthAttachmentFormat = target_depth ? VK_FORMAT_D32_SFLOAT : VK_FORMAT_UNDEFINED;
            VkGraphicsPipelineCreateInfo pipeline{ VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, &rendering }; pipeline.stageCount = 2; pipeline.pStages = stages.data();
            pipeline.pVertexInputState = &input; pipeline.pInputAssemblyState = &assembly; pipeline.pViewportState = &viewport; pipeline.pRasterizationState = &raster;
            pipeline.pMultisampleState = &samples; pipeline.pDepthStencilState = &depth_state; pipeline.pColorBlendState = &blend; pipeline.pDynamicState = &dynamic; pipeline.layout = pipeline_layout;
            VkPipeline result{}; check(vkCreateGraphicsPipelines(device, pipeline_cache, 1, &pipeline, nullptr, &result), "create dynamic rendering pipeline");
            vkDestroyShaderModule(device, fragment, nullptr); vkDestroyShaderModule(device, vertex, nullptr); return result;
        } catch (...) { if (fragment) vkDestroyShaderModule(device, fragment, nullptr); vkDestroyShaderModule(device, vertex, nullptr); throw; }
    }
    void init_shadows() {
        VkFormatProperties depth_properties{};vkGetPhysicalDeviceFormatProperties(physical,VK_FORMAT_D32_SFLOAT,&depth_properties);
        if((depth_properties.optimalTilingFeatures&(VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT|VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT)) !=
            (VK_FORMAT_FEATURE_DEPTH_STENCIL_ATTACHMENT_BIT|VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT)) throw std::runtime_error("D32 sampled shadow depth unsupported");
        for(auto& image:shadow_images) image=make_image(1024,1024,VK_FORMAT_D32_SFLOAT,
            VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT,VK_IMAGE_ASPECT_DEPTH_BIT);
        // Stock Shadowmap is comparison-linear with clamp addressing. Vulkan
        // depth-comparison filtering permits linear even without the ordinary
        // non-comparison linear-filter format bit; do not downgrade PCF to point.
        VkSamplerCreateInfo sampler_info{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO}; sampler_info.magFilter=sampler_info.minFilter=VK_FILTER_LINEAR;
        sampler_info.mipmapMode=VK_SAMPLER_MIPMAP_MODE_LINEAR; sampler_info.addressModeU=sampler_info.addressModeV=sampler_info.addressModeW=VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
        sampler_info.borderColor=VK_BORDER_COLOR_FLOAT_OPAQUE_WHITE; sampler_info.compareEnable=VK_TRUE; sampler_info.compareOp=VK_COMPARE_OP_LESS_OR_EQUAL;
        check(vkCreateSampler(device,&sampler_info,nullptr,&shadow_sampler),"create PCF shadow sampler");
        immediate([&](VkCommandBuffer command) {
            for(auto& image:shadow_images) {
                barrier(command,image.handle,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
                    VK_PIPELINE_STAGE_2_NONE,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
                VkClearDepthStencilValue clear{1,0}; VkImageSubresourceRange range{VK_IMAGE_ASPECT_DEPTH_BIT,0,1,0,1};
                vkCmdClearDepthStencilImage(command,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,&clear,1,&range);
                barrier(command,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
                    VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
            }
        });
        shadow_descriptor=allocate_set(shadow_layout);
        std::array<VkDescriptorImageInfo,4> images{};
        for(uint32_t i=0;i<4;++i) images[i]={VK_NULL_HANDLE,shadow_images[i].view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
        VkDescriptorImageInfo sampler_descriptor{shadow_sampler,VK_NULL_HANDLE,VK_IMAGE_LAYOUT_UNDEFINED};
        std::array<VkWriteDescriptorSet,2> writes{};
        for(auto& write:writes) {write.sType=VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;write.dstSet=shadow_descriptor;}
        writes[0].dstBinding=0;writes[0].descriptorCount=4;writes[0].descriptorType=VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;writes[0].pImageInfo=images.data();
        writes[1].dstBinding=1;writes[1].descriptorCount=1;writes[1].descriptorType=VK_DESCRIPTOR_TYPE_SAMPLER;writes[1].pImageInfo=&sampler_descriptor;
        vkUpdateDescriptorSets(device,2,writes.data(),0,nullptr);
        shadow_pipeline=make_pipeline(true,false,false,true,VK_FORMAT_UNDEFINED,false,true);
    }
    void render_shadows() {
        if(!shadow_count) return;
        // Menu/preview draws share the cascade images with the world. Their
        // contents no longer belong to either world shadow-cache policy.
        saved_shadows=false;shadow_image_mask&=~((1u<<std::min(4u,shadow_count))-1u);
        auto& slot=slots[slot_index];
        vkCmdBindDescriptorSets(slot.command,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline_layout,0,1,&slot.descriptor,0,nullptr);
        for(uint32_t cascade=0;cascade<std::min(4u,shadow_count);++cascade) {
            auto& image=shadow_images[cascade];
            shadow_barrier(slot.command,image,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
                VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
                VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
            VkRenderingAttachmentInfo attachment{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};attachment.imageView=image.view;attachment.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;
            attachment.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;attachment.storeOp=VK_ATTACHMENT_STORE_OP_STORE;attachment.clearValue.depthStencil={1,0};
            VkRenderingInfo rendering{VK_STRUCTURE_TYPE_RENDERING_INFO};rendering.renderArea={{0,0},{shadow_resolution,shadow_resolution}};rendering.layerCount=1;rendering.pDepthAttachment=&attachment;
            vkCmdBeginRendering(slot.command,&rendering);
            for(const auto& draw:frame_meshes) if((draw.flags&(2|4|8|256|512))==0) emit_mesh(draw,static_cast<int>(cascade));
            vkCmdEndRendering(slot.command);
            shadow_barrier(slot.command,image,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
                VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
                VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        }
    }
    // lost: the driver reported the mode lost. It still counts the swapchain as exclusive until released,
    // so release even though exclusive_held is already false.
    void release_exclusive(bool lost=false) {
#if defined(_WIN32)
        if ((exclusive_held || (lost && exclusive_swapchain)) && swapchain && vkReleaseFullScreenExclusiveModeEXT) {
            VkResult result = reflex.host_call([&]{return vkReleaseFullScreenExclusiveModeEXT(device, swapchain);});
            if (result != VK_SUCCESS && result != VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT && result != VK_ERROR_SURFACE_LOST_KHR)
                exclusive_held = false;
        }
#endif
        exclusive_held = false;
    }
    void try_acquire_exclusive(bool deny_on_failure) {
#if defined(_WIN32)
        if (!exclusive_swapchain || !exclusive_requested || !exclusive_extension || exclusive_held || exclusive_denied || !swapchain || !exclusive_monitor || !vkAcquireFullScreenExclusiveModeEXT) return;
        VkResult result = reflex.host_call([&]{return vkAcquireFullScreenExclusiveModeEXT(device, swapchain);});
        if (result == VK_SUCCESS) { exclusive_held = true; return; }
        exclusive_held = false;
        if (deny_on_failure && result != VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT) exclusive_denied = true;
#else
        (void)deny_on_failure;
#endif
    }
    // Drops exclusive presentation for this settings generation; the next build omits the exclusive chain.
    void fall_back_from_exclusive() {
        if (exclusive_fallback) return;
        exclusive_fallback = true; surface_dirty = true;
        record_count("exclusive fullscreen fallbacks", 1.0);
        if (env_flag("SE_VULKAN_EXCLUSIVE_TRACE", false)) std::fprintf(stderr, "Exclusive fullscreen: falling back to windowed presentation\n");
    }
    // A present (direct or decoupled) reported the exclusive mode lost. Release it with the driver so the
    // swapchain presents windowed again; a second loss before any present succeeds falls back for good.
    void recover_exclusive_loss() {
        if (!exclusive_lost) return;
        exclusive_lost = false;
        record_count("exclusive fullscreen losses", 1.0);
        if (!exclusive_swapchain || !swapchain) return;
        if (exclusive_released) { fall_back_from_exclusive(); return; }
        join_present(false); if (present_queue) wait_decoupled_copies();
        { std::lock_guard exclusive(queue_mutex); release_exclusive(true); }
        exclusive_released = true;
    }
    void destroy_targets(bool device_idle=false) {
        if(!device_idle){join_present(false);wait_decoupled_copies();}
        for(auto& image:decoupled.output)destroy_image(image);for(auto s:decoupled.acquire)vkDestroySemaphore(device,s,nullptr);decoupled.acquire.clear();decoupled.initialized[0]=decoupled.initialized[1]=false;decoupled.slot_value[0]=decoupled.slot_value[1]=0;
        release_exclusive();
        destroy_buffer(capture); capture_valid=false; capture_completion=0;
        destroy_image(offscreen); destroy_image(depth);
        for (auto view : swap_views) vkDestroyImageView(device, view, nullptr);
        for (auto semaphore : present_semaphores) vkDestroySemaphore(device, semaphore, nullptr);
        swap_views.clear(); swap_images.clear(); present_semaphores.clear(); image_initialized.clear();
        // Final cleanup already waited the device idle and is noexcept. Device
        // destruction ends attribution; do not enqueue new work or throw there.
        if(!device_idle){auto cleared=reflex_submissions.clear([&](VkQueue target,const VkSubmitInfo2& submit){return vkQueueSubmit2(target,1,&submit,VK_NULL_HANDLE);});
            if(!device_lost)check(cleared,"clear Reflex queue attribution");}
        reflex.reset();
        if (swapchain) vkDestroySwapchainKHR(device, swapchain, nullptr); swapchain = {}; exclusive_swapchain = false;
        offscreen_initialized = depth_initialized = last_image_valid = false;
    }
    void resize_output(uint32_t width, uint32_t height, uint32_t logical_width, uint32_t logical_height, bool sync) {
        if (recording) throw std::runtime_error("resize during an open frame");
        if (width > 16384 || height > 16384 || logical_width > 16384 || logical_height > 16384 ||
            ((width == 0 || height == 0) != (logical_width == 0 || logical_height == 0))) throw std::runtime_error("invalid render extent");
        join_present(false);flush_uploads();wait(next_completion);
        // The render timeline does not cover the presentation semaphore wait.
        if(swapchain)check(vkQueueWaitIdle(queue),"wait for presentation resize");
        // Decoupled presents run on the second queue; its presentation must also be idle before the swapchain goes.
        if(swapchain&&present_queue){wait_decoupled_copies();check(vkQueueWaitIdle(present_queue),"wait for decoupled presentation resize");}
        collect();destroy_targets();vsync = sync;
        sprite_w = logical_width; sprite_h = logical_height;
        if (!width || !height) { suspended = true; extent = { width, height }; stats.surface_ready = 0; return; }
        VkFormat previous = color_format;
        if (surface) {
            VkSurfaceCapabilitiesKHR caps{};
            // The game destroys its window while the frame-build thread may still be resizing (shutdown, window
            // recreation). A lost surface suspends output like a zero-size window; match_surface_extent polls
            // while suspended and resumes if the surface comes back.
            VkResult capsResult = vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &caps);
            if (capsResult == VK_ERROR_SURFACE_LOST_KHR) { suspended = true; extent = {}; stats.surface_ready = 0; return; }
            check(capsResult, "query surface capabilities");
            if (caps.currentExtent.width != UINT32_MAX) extent = caps.currentExtent;
            else extent = { std::clamp(width, caps.minImageExtent.width, caps.maxImageExtent.width), std::clamp(height, caps.minImageExtent.height, caps.maxImageExtent.height) };
            present_extent = extent;
            if (!extent.width || !extent.height) { suspended = true; stats.surface_ready = 0; return; }
            uint32_t count = 0; check(vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, nullptr), "query surface formats");
            std::vector<VkSurfaceFormatKHR> formats(count); check(vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, formats.data()), "query surface formats");
            hdr_active = false;
            auto chosen = formats.end();
            if ((display_flags & 1) && !hdr_denied) chosen = std::find_if(formats.begin(), formats.end(), [](const auto& f) { return f.format == VK_FORMAT_R16G16B16A16_SFLOAT && f.colorSpace == VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT; });
            if (chosen != formats.end()) hdr_active = true;
            else chosen = std::find_if(formats.begin(), formats.end(), [](const auto& f) { return f.format == VK_FORMAT_B8G8R8A8_SRGB && f.colorSpace == VK_COLOR_SPACE_SRGB_NONLINEAR_KHR; });
            if (chosen == formats.end()) chosen = std::find_if(formats.begin(), formats.end(), [](const auto& f) { return f.format == VK_FORMAT_R8G8B8A8_SRGB && f.colorSpace == VK_COLOR_SPACE_SRGB_NONLINEAR_KHR; });
            if (chosen == formats.end()) throw std::runtime_error("Surface lacks RGBA8/BGRA8 sRGB attachment required for linear UI blending");
            if ((display_flags & 1) && !hdr_active) hdr_denied = true;
            if (!(display_flags & 1)) hdr_denied = false;
            color_format = chosen->format;
            VkPresentModeKHR mode = VK_PRESENT_MODE_FIFO_KHR; swap_for_generated = false;
            if (!vsync) {
                count = 0; check(vkGetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &count, nullptr), "query present modes");
                std::vector<VkPresentModeKHR> modes(count); check(vkGetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &count, modes.data()), "query present modes");
                bool generated = (display_flags & 2) != 0;
                // Display bit 32 (HdrRender AllowTearing) also prefers IMMEDIATE; DX11 tears only without vsync too.
                bool tearing = (display_flags & 32) != 0;
                // The diagnostic override below does not arm the display service.
                // Otherwise BeginFrame treats it as a released tearing request
                // and recreates an identical swapchain on every frame.
                swap_for_generated = generated;
                if (tearing && std::find(modes.begin(), modes.end(), VK_PRESENT_MODE_IMMEDIATE_KHR) != modes.end()) mode = VK_PRESENT_MODE_IMMEDIATE_KHR;
                else if (std::find(modes.begin(), modes.end(), VK_PRESENT_MODE_MAILBOX_KHR) != modes.end()) mode = VK_PRESENT_MODE_MAILBOX_KHR;
                else if (std::find(modes.begin(), modes.end(), VK_PRESENT_MODE_IMMEDIATE_KHR) != modes.end()) mode = VK_PRESENT_MODE_IMMEDIATE_KHR;
                if (generated && mode != VK_PRESENT_MODE_IMMEDIATE_KHR && mode != VK_PRESENT_MODE_MAILBOX_KHR) fg_denied = true;
                if (!generated) fg_denied = false;
                tearing_denied = tearing && mode != VK_PRESENT_MODE_IMMEDIATE_KHR; tearing_armed = tearing && mode == VK_PRESENT_MODE_IMMEDIATE_KHR;
            }
            // Diagnostic override (SE_VULKAN_PRESENT_MODE=immediate|mailbox|fifo), used only when the surface offers the mode.
            if(const char* forced=std::getenv("SE_VULKAN_PRESENT_MODE")){std::string f(forced);VkPresentModeKHR want=f=="immediate"?VK_PRESENT_MODE_IMMEDIATE_KHR:f=="mailbox"?VK_PRESENT_MODE_MAILBOX_KHR:f=="fifo"?VK_PRESENT_MODE_FIFO_KHR:mode;
                count=0;check(vkGetPhysicalDeviceSurfacePresentModesKHR(physical,surface,&count,nullptr),"query present modes");std::vector<VkPresentModeKHR> offered(count);check(vkGetPhysicalDeviceSurfacePresentModesKHR(physical,surface,&count,offered.data()),"query present modes");
                if(std::find(offered.begin(),offered.end(),want)!=offered.end())mode=want;}
            uint32_t images = caps.minImageCount + (present_overlap&&async_present&&!decoupled_present_enabled?2:1);
            // Generated frames: the previous pair, this frame's pair and the image on screen.
            if(swap_for_generated)images=caps.minImageCount+3;
            // SE_VULKAN_SWAP_IMAGES=<n> asks for more images (diagnostic: does the present call block on a full flip queue? C1).
            if(const char* wanted=std::getenv("SE_VULKAN_SWAP_IMAGES")){long n=std::strtol(wanted,nullptr,10);if(n>long(images)&&n<=8)images=uint32_t(n);}
            if (caps.maxImageCount) images = std::min(images, caps.maxImageCount);
            swap_spare_images=images>caps.minImageCount?images-caps.minImageCount:0u;
            VkSwapchainCreateInfoKHR swap{ VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR }; swap.surface = surface; swap.minImageCount = images;
            swap.imageFormat = color_format; swap.imageColorSpace = chosen->colorSpace; swap.imageExtent = extent; swap.imageArrayLayers = 1;
            swap.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT; readback_supported = (caps.supportedUsageFlags & VK_IMAGE_USAGE_TRANSFER_SRC_BIT) != 0;
            swap_transfer = (caps.supportedUsageFlags & (VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT)) == (VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT);
            if (readback_supported) swap.imageUsage |= VK_IMAGE_USAGE_TRANSFER_SRC_BIT;
            if (swap_transfer) swap.imageUsage |= VK_IMAGE_USAGE_TRANSFER_DST_BIT;
            const VkImageUsageFlags attachment_usage = swap.imageUsage;
            // Steam binds its own storage view using the swapchain's base format.
            // Keep the renderer's sRGB attachment for linear blending and encoding.
            const VkFormat unorm = color_format == VK_FORMAT_B8G8R8A8_SRGB ? VK_FORMAT_B8G8R8A8_UNORM :
                color_format == VK_FORMAT_R8G8B8A8_SRGB ? VK_FORMAT_R8G8B8A8_UNORM : VK_FORMAT_UNDEFINED;
            const VkFormat view_formats[] = { unorm, color_format };
            VkImageFormatListCreateInfo format_list{VK_STRUCTURE_TYPE_IMAGE_FORMAT_LIST_CREATE_INFO};
            format_list.viewFormatCount = 2;
            format_list.pViewFormats = view_formats;
            if (steam_mutable_swapchain && unorm != VK_FORMAT_UNDEFINED &&
                (caps.supportedUsageFlags & VK_IMAGE_USAGE_STORAGE_BIT) &&
                std::any_of(formats.begin(), formats.end(), [&](const auto& format) {
                    return format.format == unorm && format.colorSpace == chosen->colorSpace;
                })) {
                VkFormatProperties properties{};
                vkGetPhysicalDeviceFormatProperties(physical, unorm, &properties);
                VkPhysicalDeviceImageFormatInfo2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2};
                query.pNext = &format_list;
                query.format = unorm;
                query.type = VK_IMAGE_TYPE_2D;
                query.tiling = VK_IMAGE_TILING_OPTIMAL;
                query.usage = attachment_usage | VK_IMAGE_USAGE_STORAGE_BIT;
                query.flags = VK_IMAGE_CREATE_MUTABLE_FORMAT_BIT | VK_IMAGE_CREATE_EXTENDED_USAGE_BIT;
                VkImageFormatProperties2 supported{VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2};
                if ((properties.optimalTilingFeatures & VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT) &&
                    vkGetPhysicalDeviceImageFormatProperties2(physical, &query, &supported) == VK_SUCCESS &&
                    extent.width <= supported.imageFormatProperties.maxExtent.width &&
                    extent.height <= supported.imageFormatProperties.maxExtent.height) {
                    swap.flags |= VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR;
                    swap.imageFormat = unorm;
                    swap.imageUsage = query.usage;
                    swap.pNext = &format_list;
                }
            }
            swap.imageSharingMode = VK_SHARING_MODE_EXCLUSIVE; swap.preTransform = caps.currentTransform;
            swap.compositeAlpha = VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR;
            if (!(caps.supportedCompositeAlpha & swap.compositeAlpha)) {
                for (uint32_t alpha : { 1u, 2u, 4u, 8u }) if (caps.supportedCompositeAlpha & alpha) { swap.compositeAlpha = static_cast<VkCompositeAlphaFlagBitsKHR>(alpha); break; }
            }
            swap.presentMode = mode; swap.clipped = VK_TRUE;
#if defined(_WIN32)
            VkSurfaceFullScreenExclusiveWin32InfoEXT exclusive_win32{ VK_STRUCTURE_TYPE_SURFACE_FULL_SCREEN_EXCLUSIVE_WIN32_INFO_EXT };
            VkSurfaceFullScreenExclusiveInfoEXT exclusive_info{ VK_STRUCTURE_TYPE_SURFACE_FULL_SCREEN_EXCLUSIVE_INFO_EXT };
            bool exclusive_chain = false;
            exclusive_denied = false; exclusive_held = false;
            exclusive_lost = exclusive_released = false;
            if (exclusive_requested && !exclusive_fallback && exclusive_extension && exclusive_monitor && vkGetPhysicalDeviceSurfaceCapabilities2KHR) {
                exclusive_win32.hmonitor = static_cast<HMONITOR>(exclusive_monitor);
                exclusive_info.pNext = &exclusive_win32;
                exclusive_info.fullScreenExclusive = VK_FULL_SCREEN_EXCLUSIVE_APPLICATION_CONTROLLED_EXT;
                VkPhysicalDeviceSurfaceInfo2KHR surface_info{ VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SURFACE_INFO_2_KHR, &exclusive_info };
                surface_info.surface = surface;
                VkSurfaceCapabilitiesFullScreenExclusiveEXT exclusive_caps{ VK_STRUCTURE_TYPE_SURFACE_CAPABILITIES_FULL_SCREEN_EXCLUSIVE_EXT };
                VkSurfaceCapabilities2KHR caps2{ VK_STRUCTURE_TYPE_SURFACE_CAPABILITIES_2_KHR, &exclusive_caps };
                if (vkGetPhysicalDeviceSurfaceCapabilities2KHR(physical, &surface_info, &caps2) == VK_SUCCESS && exclusive_caps.fullScreenExclusiveSupported) {
                    exclusive_win32.pNext = swap.pNext;
                    swap.pNext = &exclusive_info; exclusive_chain = true;
                }
            }
#endif
            VkSwapchainLatencyCreateInfoNV reflex_swap{VK_STRUCTURE_TYPE_SWAPCHAIN_LATENCY_CREATE_INFO_NV};
            if(reflex_extension){reflex_swap.pNext=swap.pNext;reflex_swap.latencyModeEnable=VK_TRUE;swap.pNext=&reflex_swap;}
            if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex before swapchain create: enabled=%u\n",reflex_extension?1u:0u);
            check(vkCreateSwapchainKHR(device, &swap, nullptr, &swapchain), "create swapchain");
            if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex after swapchain create\n");
            if(reflex_extension){reflex.bind(device,swapchain,reflex_version,{vkSetLatencySleepModeNV,vkLatencySleepNV,vkSetLatencyMarkerNV,vkCreateSemaphore,vkDestroySemaphore,vkWaitSemaphores,vkGetLatencyTimingsNV});reflex_submissions.bind(device,reflex_version);}
            if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex session bound\n");
#if defined(_WIN32)
            exclusive_swapchain = exclusive_chain;
            if (exclusive_chain) try_acquire_exclusive(true);
            // Acquisition can resize the window or switch the display mode under the swapchain just built.
            // Rebuild at the new extent on the next frame; if acquiring moves it again, stop acquiring.
            if (exclusive_held) {
                VkSurfaceCapabilitiesKHR after{};
                if (vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &after) == VK_SUCCESS && after.currentExtent.width != UINT32_MAX &&
                    (after.currentExtent.width != extent.width || after.currentExtent.height != extent.height)) {
                    surface_poll_due = true;
                    if (++exclusive_extent_moves >= 2) fall_back_from_exclusive();
                } else exclusive_extent_moves = 0;
            }
            if (env_flag("SE_VULKAN_EXCLUSIVE_TRACE", false) && exclusive_requested)
                std::fprintf(stderr, "Exclusive fullscreen: swapchain %ux%u chain=%u held=%u denied=%u fallback=%u\n", extent.width, extent.height,
                    exclusive_chain ? 1u : 0u, exclusive_held ? 1u : 0u, exclusive_denied ? 1u : 0u, exclusive_fallback ? 1u : 0u);
#endif
            actual_present_mode=mode;++swapchain_generation;
            count = 0; check(vkGetSwapchainImagesKHR(device, swapchain, &count, nullptr), "query swap images"); swap_images.resize(count);
            if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex swapchain image count=%u\n",count);
            check(vkGetSwapchainImagesKHR(device, swapchain, &count, swap_images.data()), "query swap images");
            if(env_flag("SE_VULKAN_REFLEX_TRACE",false))std::fprintf(stderr,"Reflex swapchain images retrieved\n");
            for (VkImage image : swap_images) {
                if (validation && vkSetDebugUtilsObjectNameEXT) {
                    VkDebugUtilsObjectNameInfoEXT name{VK_STRUCTURE_TYPE_DEBUG_UTILS_OBJECT_NAME_INFO_EXT};
                    name.objectType = VK_OBJECT_TYPE_IMAGE;
                    name.objectHandle = reinterpret_cast<uintptr_t>(image);
                    name.pObjectName = "SE-Vulkan swapchain image";
                    vkSetDebugUtilsObjectNameEXT(device, &name);
                }
                VkImageViewCreateInfo view{ VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO }; view.image = image; view.viewType = VK_IMAGE_VIEW_TYPE_2D;
                view.format = color_format; view.subresourceRange = { VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1 };
                VkImageViewUsageCreateInfo view_usage{VK_STRUCTURE_TYPE_IMAGE_VIEW_USAGE_CREATE_INFO};
                if (swap.flags & VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR) {
                    view_usage.usage = attachment_usage;
                    view.pNext = &view_usage;
                }
                VkImageView result{}; check(vkCreateImageView(device, &view, nullptr, &result), "create swap view"); swap_views.push_back(result);
                VkSemaphoreCreateInfo semaphore{ VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO }; VkSemaphore signal{};
                check(vkCreateSemaphore(device, &semaphore, nullptr, &signal), "create presentation semaphore"); present_semaphores.push_back(signal);
            }
            image_initialized.resize(count, false);
            if(decoupled_present_enabled&&present_queue&&swap_transfer){
                for(auto& image:decoupled.output)image=make_image(extent.width,extent.height,color_format,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
                decoupled.size=extent;uint32_t ring=count+1;
                if(!decoupled.pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=present_cross_family()?present_family:queue_family;info.flags=VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;check(vkCreateCommandPool(device,&info,nullptr,&decoupled.pool),"create present copy pool");}
                if(!decoupled.timeline){VkSemaphoreTypeCreateInfo type{VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO};type.semaphoreType=VK_SEMAPHORE_TYPE_TIMELINE;VkSemaphoreCreateInfo info{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO,&type};check(vkCreateSemaphore(device,&info,nullptr,&decoupled.timeline),"create present copy timeline");}
                while(decoupled.commands.size()<ring){VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=decoupled.pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_PRIMARY;allocation.commandBufferCount=1;VkCommandBuffer created{};check(vkAllocateCommandBuffers(device,&allocation,&created),"allocate present copy command");decoupled.commands.push_back(created);decoupled.command_done.push_back(0);}
                for(uint32_t i=0;i<ring;++i){VkSemaphoreCreateInfo info{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};VkSemaphore s{};check(vkCreateSemaphore(device,&info,nullptr,&s),"create present acquire semaphore");decoupled.acquire.push_back(s);}
            }
        } else {
            color_format = VK_FORMAT_R8G8B8A8_SRGB; extent = present_extent = { width, height }; readback_supported = true;
            offscreen = make_image(width, height, color_format, VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT, VK_IMAGE_ASPECT_COLOR_BIT);
        }
        depth = make_image(extent.width, extent.height, VK_FORMAT_D32_SFLOAT, VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT, VK_IMAGE_ASPECT_DEPTH_BIT);
        if (!sprite_pipeline || previous != color_format) {
            if (sprite_pipeline) vkDestroyPipeline(device, sprite_pipeline, nullptr);
            if (additive_pipeline) vkDestroyPipeline(device, additive_pipeline, nullptr);
            if (sprite_premul_pipeline) vkDestroyPipeline(device, sprite_premul_pipeline, nullptr);
            if (sprite_premul_additive_pipeline) vkDestroyPipeline(device, sprite_premul_additive_pipeline, nullptr);
            if (mesh_pipeline) vkDestroyPipeline(device, mesh_pipeline, nullptr);
            if (transparent_pipeline) vkDestroyPipeline(device, transparent_pipeline, nullptr);
            if (mesh_additive_pipeline) vkDestroyPipeline(device, mesh_additive_pipeline, nullptr);
            if (skybox_pipeline) vkDestroyPipeline(device,skybox_pipeline,nullptr);
            if (mesh_additive_top_pipeline) vkDestroyPipeline(device,mesh_additive_top_pipeline,nullptr);
            sprite_pipeline = additive_pipeline = mesh_pipeline = transparent_pipeline = mesh_additive_pipeline = skybox_pipeline = mesh_additive_top_pipeline = {};
            sprite_premul_pipeline=sprite_premul_additive_pipeline={};
            sprite_pipeline = make_pipeline(false, false); additive_pipeline = make_pipeline(false, true); mesh_pipeline = make_pipeline(true, false);
            sprite_premul_pipeline = make_pipeline(false,false,false,true,VK_FORMAT_UNDEFINED,false,false,false,true);
            sprite_premul_additive_pipeline = make_pipeline(false,true,false,true,VK_FORMAT_UNDEFINED,false,false,false,true);
            transparent_pipeline = make_pipeline(true, false, true); mesh_additive_pipeline = make_pipeline(true, true, true);
            skybox_pipeline=make_pipeline(true,false,false,true,VK_FORMAT_UNDEFINED,true);
            mesh_additive_top_pipeline=make_pipeline(true,true,true,true,VK_FORMAT_UNDEFINED,false,false,true);
            for (auto& line : line_pipelines) { if (line) vkDestroyPipeline(device, line, nullptr); line = {}; }
            line_pipelines[0] = make_pipeline(false,false,false,true,VK_FORMAT_UNDEFINED,false,false,false,true,true,true);
            line_pipelines[1] = make_pipeline(false,false,false,true,VK_FORMAT_UNDEFINED,false,false,true,true,true,true);
        }
        if (!lcd_pipeline) {
            // Stock offscreen sprites preserve destination alpha. In a world
            // ColorMetal texture that channel is metalness, not sprite opacity.
            lcd_pipeline = make_pipeline(false,false,false,false,VK_FORMAT_R8G8B8A8_SRGB,false,false,false,false,false); lcd_additive_pipeline = make_pipeline(false,true,false,false,VK_FORMAT_R8G8B8A8_SRGB,false,false,false,false,false);
            lcd_premul_pipeline=make_pipeline(false,false,false,false,VK_FORMAT_R8G8B8A8_SRGB,false,false,false,true,false);
            lcd_premul_additive_pipeline=make_pipeline(false,true,false,false,VK_FORMAT_R8G8B8A8_SRGB,false,false,false,true,false);
        }
        suspended = false; stats.width = extent.width; stats.height = extent.height; stats.surface_ready = 1;
    }
    void resize(uint32_t width, uint32_t height, bool sync) { resize_output(width,height,width,height,sync); }
    void texture_descriptors(Texture& texture) {
        VkDescriptorImageInfo image{ VK_NULL_HANDLE,texture.image.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
        std::array<VkWriteDescriptorSet,5> writes{};
        for (uint32_t i=0;i<5;++i) {
            writes[i].sType=VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET; writes[i].dstBinding=i; writes[i].descriptorCount=1;
            writes[i].descriptorType=i==1?VK_DESCRIPTOR_TYPE_SAMPLER:VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
            writes[i].pImageInfo=&image;
        }
        for(uint32_t variant=0;variant<2;++variant) {
            auto& descriptor=variant?texture.sprite_descriptor:texture.descriptor;
            descriptor=allocate_set(texture_layout);
            VkDescriptorImageInfo sample{variant?sprite_sampler:sampler,VK_NULL_HANDLE,VK_IMAGE_LAYOUT_UNDEFINED};
            for(auto& write:writes) write.dstSet=descriptor;
            writes[1].pImageInfo=&sample;
            vkUpdateDescriptorSets(device,static_cast<uint32_t>(writes.size()),writes.data(),0,nullptr);
        }
    }
    void upload_texture(uint64_t id, uint32_t width, uint32_t height, uint32_t format, bool srgb, const void* data, uint64_t bytes, bool internal = false, uint32_t mip_count = 1) {
        if (recording) throw std::runtime_error("resource upload must precede begin_frame");
        if ((!id && !internal) || !data || !width || !height || width > 16384 || height > 16384 || format > 9 || (format==9 && srgb)) throw std::runtime_error("invalid texture arguments");
        static const VkFormat linear[] = { VK_FORMAT_R8G8B8A8_UNORM,VK_FORMAT_B8G8R8A8_UNORM,VK_FORMAT_BC1_RGBA_UNORM_BLOCK,VK_FORMAT_BC2_UNORM_BLOCK,
            VK_FORMAT_BC3_UNORM_BLOCK,VK_FORMAT_BC4_UNORM_BLOCK,VK_FORMAT_BC5_UNORM_BLOCK,VK_FORMAT_BC6H_UFLOAT_BLOCK,VK_FORMAT_BC7_UNORM_BLOCK,VK_FORMAT_R16G16_SFLOAT };
        static const VkFormat gamma[] = { VK_FORMAT_R8G8B8A8_SRGB,VK_FORMAT_B8G8R8A8_SRGB,VK_FORMAT_BC1_RGBA_SRGB_BLOCK,VK_FORMAT_BC2_SRGB_BLOCK,
            VK_FORMAT_BC3_SRGB_BLOCK,VK_FORMAT_BC4_UNORM_BLOCK,VK_FORMAT_BC5_UNORM_BLOCK,VK_FORMAT_BC6H_UFLOAT_BLOCK,VK_FORMAT_BC7_SRGB_BLOCK,VK_FORMAT_R16G16_SFLOAT };
        uint32_t maximum_mips=1;
        for(uint32_t size=std::max(width,height);size>1;size/=2) ++maximum_mips;
        if(!mip_count || mip_count>maximum_mips) throw std::runtime_error("invalid texture mip count");
        uint64_t expected=0;uint32_t mip_width=width,mip_height=height;
        std::vector<VkBufferImageCopy> copies(mip_count);
        for(uint32_t mip=0;mip<mip_count;++mip) {
            auto& copy=copies[mip];copy.bufferOffset=expected;copy.imageSubresource={VK_IMAGE_ASPECT_COLOR_BIT,mip,0,1};copy.imageExtent={mip_width,mip_height,1};
            expected+=(format<2 || format==9)?uint64_t(mip_width)*mip_height*4:uint64_t((mip_width+3)/4)*((mip_height+3)/4)*((format==2 || format==5)?8:16);
            mip_width=std::max(1u,mip_width/2);mip_height=std::max(1u,mip_height/2);
        }
        if (bytes != expected) throw std::runtime_error("Texture byte count does not match format/extent");
        VkFormat selected = srgb ? gamma[format] : linear[format]; VkFormatProperties properties{}; vkGetPhysicalDeviceFormatProperties(physical, selected, &properties);
        if (!(properties.optimalTilingFeatures & VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT)) throw std::runtime_error("Texture format unsupported by device");
        Buffer staging = make_buffer(bytes, VK_BUFFER_USAGE_TRANSFER_SRC_BIT, true); Texture texture{};
        try {
            std::memcpy(staging.mapped, data, static_cast<size_t>(bytes)); check(vmaFlushAllocation(allocator, staging.memory, 0, bytes), "flush texture staging");
            // Transfer source: build_compressed_voxel_array copies block-compressed layers straight from these images.
            texture.image = make_image(width, height, selected, VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT, VK_IMAGE_ASPECT_COLOR_BIT,mip_count);
            if(width>32&&height>32&&mip_count>1){
                VkImageViewCreateInfo view{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};
                view.image=texture.image.handle;view.viewType=VK_IMAGE_VIEW_TYPE_2D;view.format=selected;
                for(uint32_t skip=1;skip<=2;++skip){
                    uint32_t first=std::min(skip,mip_count-1);
                    view.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,first,mip_count-first,0,1};
                    check(vkCreateImageView(device,&view,nullptr,&texture.detail_views[skip-1]),"create model texture detail view");
                }
            }
            immediate([&](VkCommandBuffer cmd) {
                barrier(cmd, texture.image.handle, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_NONE, 0, VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT,mip_count);
                vkCmdCopyBufferToImage(cmd, staging.handle, texture.image.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, mip_count, copies.data());
                barrier(cmd, texture.image.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_WRITE_BIT, VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT, VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,mip_count);
            });
            texture_descriptors(texture);
            texture.source_format=selected;texture.source_width=width;texture.source_height=height;texture.source_mips=mip_count;
            if(format==8&&width==4&&height==4&&mip_count==1&&bytes==16){texture.has_block=true;std::memcpy(texture.block.data(),data,16);}
            if (auto old = textures.find(id); old != textures.end()) { retired.push_back({ next_completion,old->second,{} }); old->second = texture; recycle_cached_texture(id); }
            else textures.emplace(id, texture);
            stats.uploaded_bytes += bytes; stats.textures = textures.size();
        } catch (...) { if(batch_command)wait(next_completion);destroy_buffer(staging); destroy_texture(texture); throw; }
        destroy_buffer(staging); collect();
    }
    struct PendingStream {uint32_t width{},height{},format{};std::vector<uint8_t> data;bool queued{};sevk_reflex::Output output{};};
    std::mutex stream_mutex;std::unordered_map<uint64_t,PendingStream> pending_streams;
    void apply_pending_stream(uint64_t id){std::vector<uint8_t> data;uint32_t width,height,format;sevk_reflex::Output output;
        {std::lock_guard s(stream_mutex);auto& pending=pending_streams[id];pending.queued=false;data.swap(pending.data);width=pending.width;height=pending.height;format=pending.format;output=pending.output;}
        // Unbound decoder/streaming work belongs to the consuming output. A
        // bound producer instead retains the owner of the actual latest bytes.
        output=reflex_normalize(output);if(!output.parent)output=reflex_output();
        sevk_reflex::OutputScope stream_scope(this,output);
        if(!data.empty())update_stream_texture(id,width,height,format,data.data(),data.size());
        std::lock_guard s(stream_mutex);auto& pending=pending_streams[id];if(pending.data.empty()){data.clear();pending.data.swap(data);} // keep the capacity
    }
    void update_stream_texture(uint64_t id,uint32_t width,uint32_t height,uint32_t format,const void* rgba,uint64_t bytes) {
        if(recording || !id || !rgba || !width || !height || format>1 || width>16384 || height>16384 || bytes!=uint64_t(width)*height*4)
            throw std::runtime_error("invalid streaming texture update");
        auto found=textures.find(id);
        if(found==textures.end() || found->second.stream_width!=width || found->second.stream_height!=height || found->second.stream_format!=format){
            upload_texture(id,width,height,format,true,rgba,bytes);auto& texture=textures.at(id);texture.stream_width=width;texture.stream_height=height;texture.stream_format=format;return;
        }
        Buffer staging=make_buffer(bytes,VK_BUFFER_USAGE_TRANSFER_SRC_BIT,true);
        try {
            std::memcpy(staging.mapped,rgba,size_t(bytes));check(vmaFlushAllocation(allocator,staging.memory,0,bytes),"flush media staging");
            auto image=found->second.image.handle;
            immediate([&](VkCommandBuffer cmd){
                // Upload and sprite draws use the same graphics queue. This includes
                // reads from older submitted frames and LCD/offscreen consumers.
                barrier(cmd,image,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
                VkBufferImageCopy copy{};copy.imageSubresource={VK_IMAGE_ASPECT_COLOR_BIT,0,0,1};copy.imageExtent={width,height,1};
                vkCmdCopyBufferToImage(cmd,staging.handle,image,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&copy);
                barrier(cmd,image,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
            });stats.uploaded_bytes+=bytes;
        }catch(...){if(batch_command)wait(next_completion);destroy_buffer(staging);throw;}
        destroy_buffer(staging);
    }
    void upload_mesh(uint64_t id, const SevkVertex* vertices, uint32_t vertex_count, const uint32_t* indices, uint32_t index_count) {
        if (recording) throw std::runtime_error("resource upload must precede begin_frame");
        if (!id || !vertices || !indices || !vertex_count || !index_count || index_count % 3 || vertex_count > 16 * 1024 * 1024 || index_count > 64 * 1024 * 1024)
            throw std::runtime_error("invalid mesh arguments");
        for (uint32_t i = 0; i < index_count; ++i) if (indices[i] >= vertex_count) throw std::runtime_error("mesh index exceeds vertex count");
        Mesh mesh{}; Buffer staging{};
        try {
            const uint64_t vertex_bytes=uint64_t(vertex_count)*sizeof(SevkVertex), index_bytes=uint64_t(index_count)*sizeof(uint32_t);
            staging=make_buffer(vertex_bytes+index_bytes,VK_BUFFER_USAGE_TRANSFER_SRC_BIT,true);
            std::memcpy(staging.mapped,vertices,static_cast<size_t>(vertex_bytes));
            std::memcpy(static_cast<uint8_t*>(staging.mapped)+vertex_bytes,indices,static_cast<size_t>(index_bytes));
            check(vmaFlushAllocation(allocator,staging.memory,0,vertex_bytes+index_bytes),"flush mesh staging");
            mesh.vertices=make_buffer(vertex_bytes,ray_geometry_usage(VK_BUFFER_USAGE_VERTEX_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT),false);
            mesh.indices=make_buffer(index_bytes,ray_geometry_usage(VK_BUFFER_USAGE_INDEX_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT),false);
            immediate([&](VkCommandBuffer command) {
                const VkBufferCopy vertices_copy{0,0,vertex_bytes}, indices_copy{vertex_bytes,0,index_bytes};
                vkCmdCopyBuffer(command,staging.handle,mesh.vertices.handle,1,&vertices_copy);
                vkCmdCopyBuffer(command,staging.handle,mesh.indices.handle,1,&indices_copy);
                std::array<VkBufferMemoryBarrier2,2> barriers{};
                for(auto& barrier:barriers) {
                    barrier.sType=VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2;
                    barrier.srcStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;barrier.srcAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;
                    barrier.dstStageMask=VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT;
                    barrier.srcQueueFamilyIndex=barrier.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;barrier.size=VK_WHOLE_SIZE;
                }
                barriers[0].buffer=mesh.vertices.handle;barriers[0].dstAccessMask=VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT;
                barriers[1].buffer=mesh.indices.handle;barriers[1].dstAccessMask=VK_ACCESS_2_INDEX_READ_BIT;
                VkDependencyInfo dependency{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};dependency.bufferMemoryBarrierCount=2;dependency.pBufferMemoryBarriers=barriers.data();
                vkCmdPipelineBarrier2(command,&dependency);
            });
            destroy_buffer(staging);stats.uploaded_bytes+=vertex_bytes+index_bytes;mesh.index_count=index_count;mesh.ray_stamp=++ray.geometry_stamp;
            if (auto old = meshes.find(id); old != meshes.end()) { retired.push_back({ next_completion,{},old->second }); old->second = mesh; }
            else meshes.emplace(id, mesh);
            stats.meshes = meshes.size();
        } catch (...) { destroy_buffer(staging);destroy_mesh(mesh); throw; }
        collect();
    }
    // Win32 currentExtent is the client size. A settings change can resize the HWND
    // after the swapchain was created, and present then keeps the old image in the
    // left of the window. Recreate to the live extent without stopping presentation.
    // vkGetPhysicalDeviceSurfaceCapabilitiesKHR costs about 1.5 ms per call on Windows, so a presenting
    // swapchain polls every SE_VULKAN_SURFACE_POLL_FRAMES frames (default 16; 1 polls every frame).
    // A suboptimal present or acquire, a suspended output or a missing swapchain polls at once;
    // out-of-date results already resize through surface_dirty.
    uint32_t surface_poll_frames=[]{const char* v=std::getenv("SE_VULKAN_SURFACE_POLL_FRAMES");long n=v?std::strtol(v,nullptr,10):16;return uint32_t(n<1?1:n>600?600:n);}();
    uint32_t surface_poll_count{};bool surface_poll_due{};
    void match_surface_extent() {
        if (!surface || recording) return;
        if (swapchain && !suspended && !surface_poll_due && ++surface_poll_count < surface_poll_frames) return;
        surface_poll_count=0;surface_poll_due=false;
        VkSurfaceCapabilitiesKHR caps{};
        if (vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &caps) != VK_SUCCESS) return;
        if (caps.currentExtent.width == 0xFFFFFFFFu) return;
        if (!caps.currentExtent.width || !caps.currentExtent.height) return;
        if (swapchain && !suspended && caps.currentExtent.width == extent.width && caps.currentExtent.height == extent.height) return;
        uint32_t logical_w = sprite_w ? sprite_w : caps.currentExtent.width, logical_h = sprite_h ? sprite_h : caps.currentExtent.height;
        resize_output(caps.currentExtent.width, caps.currentExtent.height, logical_w, logical_h, vsync);
    }
    // The scRGB surface format follows the Windows HDR switch, which can change while the game runs.
    bool surface_offers_scrgb() {
        uint32_t count = 0;
        if (!surface || vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, nullptr) != VK_SUCCESS || !count) return false;
        std::vector<VkSurfaceFormatKHR> formats(count);
        if (vkGetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &count, formats.data()) != VK_SUCCESS) return false;
        return std::any_of(formats.begin(), formats.begin() + count, [](const auto& f) { return f.format == VK_FORMAT_R16G16B16A16_SFLOAT && f.colorSpace == VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT; });
    }
    // Pipeline report only: begin_frame wall time per stage (surface, uploads, counts, fence, collect, light tiles, descriptors and reset, commands).
    uint64_t begin_lap_us[8]{};
    // Pipeline report only, per frame, microseconds: launch->record start, record start->acquired, acquired->submit,
    // slot submit->fence wait start (age), fence wait, frames whose fence was not yet signaled when begin_frame waited.
    bool tl_pipelined{}; // timeline counts only pipelined end_frames
    std::chrono::steady_clock::time_point tl_launch{},tl_submit[2]{};uint64_t tl_us[5]{},tl_frames{},tl_waited{};
    static uint64_t tl_since(std::chrono::steady_clock::time_point from){return uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-from).count());}
    int begin_frame(const SevkFrameInfo& frame) {
        gap_mark("gap begin_frame start us");if(tl_waited_frame)gap_mark("gap waited frame begin_frame us");struct GapEnd{Renderer* r;~GapEnd(){r->gap_mark("gap begin_frame end us");}} gap_end{this};
        auto lap_at=std::chrono::steady_clock::now();auto lap=[&](int i){auto now=std::chrono::steady_clock::now();begin_lap_us[i]+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(now-lap_at).count());lap_at=now;};
        if(!frame_fault.empty())throw std::runtime_error("an earlier frame failed: "+frame_fault);
        submitted_frame=frame;jitter_begin_frame();
        guest.depth_ready=0;++guest.catalog_epoch;
        if(!deferred_acquire)join_present();
        if(!recording)recover_exclusive_loss();
        match_surface_extent();lap(0);
        if (recording) throw std::runtime_error("frame already begun");
        update_mip_bias();
        // A denied HDR request latched for the session, so turning Windows HDR on after launch left the game SDR.
        // Re-check the surface about once a second: retry when scRGB appears, fall back when it goes away.
        bool lost_hdr=false;
        if(swapchain&&(display_flags&1)&&(hdr_denied||hdr_active)&&++hdr_probe_frames>=60){hdr_probe_frames=0;bool offered=surface_offers_scrgb();
            if(hdr_denied&&offered)hdr_denied=false;else if(hdr_active&&!offered)lost_hdr=true;}
        bool want_hdr=(display_flags&1)&&!hdr_denied&&!hdr_active;
        bool drop_hdr=(!(display_flags&1)&&hdr_active)||lost_hdr;
        bool want_immediate=((display_flags&32)&&!tearing_denied)&&!vsync&&actual_present_mode!=VK_PRESENT_MODE_IMMEDIATE_KHR;
        // Releasing tearing returns to the ordinary no-vsync mode (MAILBOX when available).
        want_immediate|=tearing_armed&&!(display_flags&(2|32))&&!vsync;if(!(display_flags&32))tearing_denied=false;
        // Frame generation needs its present mode and spare images; releasing it returns to the ordinary chain.
        want_immediate|=swap_for_generated!=((display_flags&2)&&!vsync);
        // Recreate for HDR or immediate present without replacing the selected
        // resolution. Passing the window extent here made borderless render at
        // the desktop size while the game still laid the HUD out at the mode.
        if(swapchain&&extent.width&&extent.height&&(want_hdr||drop_hdr||want_immediate)){uint32_t logical_w=sprite_w?sprite_w:extent.width,logical_h=sprite_h?sprite_h:extent.height;resize_output(extent.width,extent.height,logical_w,logical_h,vsync);}
        if(surface_dirty){surface_dirty=false;uint32_t logical_w=sprite_w?sprite_w:extent.width,logical_h=sprite_h?sprite_h:extent.height;if(extent.width&&extent.height)resize_output(extent.width,extent.height,logical_w,logical_h,vsync);}
        end_uploads();lap(1);
        // Plan 4: no recording is in flight here; frame N takes the GPU-scene inputs Build queued for it.
        latch_opaque_reference_frame();
        if (suspended) {opaque_reference.latch_unbegun=false;return 1;}
        performance=SevkPerformanceStats{sizeof(SevkPerformanceStats),SEVK_ABI_VERSION};
        performance.queue_us=world.current().queue_us;performance.logical_draws=performance.submitted_draws=uint32_t(queued_draw_count()+(cells_emit_pending&&cells.scene.ready()&&!cells.scene.building()?cells.scene.emitted().size():0));
        auto& slot = slots[slot_index];lap(2);
        auto slot_stamp=std::chrono::steady_clock::now();
        auto slot_take=[&](){auto now=std::chrono::steady_clock::now();uint32_t elapsed=(uint32_t)std::chrono::duration_cast<std::chrono::microseconds>(now-slot_stamp).count();slot_stamp=now;return elapsed;};
        if(slot.completion&&tl_submit[slot_index].time_since_epoch().count()){uint64_t done{};vkGetSemaphoreCounterValue(device,timeline,&done);tl_us[3]+=tl_since(tl_submit[slot_index]);if(done<slot.completion)++tl_waited;}
        {auto fence_at=std::chrono::steady_clock::now();render_wait_stage=3;wait(slot.completion);render_wait_stage=0;tl_us[4]+=tl_since(fence_at);}
        latch_opaque_reference_slot();
        // Display bit 64 (HdrRender LowLatencyMode): DX11 sets MaximumFrameLatency 1, so also drain the previous frame.
        if(display_flags&64)wait(slots[(slot_index+1)%slots.size()].completion);
        work.wait_us=slot_take();lap(3); collect();lap(4);sample_light_tiles(slot_index);lap(5);
        if (!slot.draw_descriptors.empty()) {
            check(vkFreeDescriptorSets(device, descriptors, static_cast<uint32_t>(slot.draw_descriptors.size()), slot.draw_descriptors.data()), "recycle draw descriptors");
            slot.draw_descriptors.clear();
            slot.materials.clear();
        }
        target_ready=true;
        start_present_watchdog();{bool next=decoupled_ready();if(next!=frame_decoupled){join_present();decoupled.initialized[0]=decoupled.initialized[1]=false;std::fill(image_initialized.begin(),image_initialized.end(),false);}frame_decoupled=next;}
        // The submit worker can be creating decoupled.thread for the first frame. Poll the
        // mutex-protected results directly, which also works before the first result exists.
        if(frame_decoupled){drain_decoupled(false);uint64_t n=worker_tasks.exchange(0);if(n){const char* names[6]{"worker reuse wait us","worker acquire us","worker record submit us","worker copy wait us","worker present us","worker present cpu us"};for(int i=0;i<6;++i)record_count(names[i],double(worker_ns[i].exchange(0))/1000.0/double(n));}}
        if(!frame_decoupled && !deferred_acquire && acquire_frame_image(slot,true))return 1;
        work.acquire_us=slot_take();
        check(vkResetCommandPool(device, slot.pool, 0), "reset frame commands"); slot.split=false; work.reset_us=slot_take();lap(6);
        NativeFrame constants{}; constants.frame = frame; constants.light_count = std::min(64u,light_count);
        // The preview shader has its own fixed ABI. Stock world lighting reads
        // the complete storage buffer built by world_light_data instead.
        std::memcpy(constants.lights, lights.data(), constants.light_count * sizeof(SevkLight));
        std::memcpy(constants.shadow_matrices,shadow_matrices,sizeof(constants.shadow_matrices)); std::memcpy(constants.shadow_splits,shadow_splits,sizeof(constants.shadow_splits)); constants.shadow_count=std::min(4u,shadow_count);
        std::memcpy(slot.uniform.mapped, &constants, sizeof(constants)); check(vmaFlushAllocation(allocator, slot.uniform.memory, 0, sizeof(constants)), "flush frame constants");
        reflex_frame=reflex_output();reflex_deferred_primary=reflex_frame.parent!=0;
        if(!reflex_deferred_primary){VkCommandBufferBeginInfo begin{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO }; begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            check(vkBeginCommandBuffer(slot.command, &begin), "begin frame command"); frame_mark("frame begin");}
        // With two build stages an allocation above, after end_uploads (a grown GPU-scene slot buffer), reopens the
        // lazy batch. Left open, it would collect this recording's uploads and submit them after the frame that reads
        // them, signalling a timeline value below the frame's (VUID-VkSubmitInfo2-semaphore-03882).
        end_uploads();
        frame_meshes.clear(); frame_sprites.clear(); frame_lines[0].clear(); frame_lines[1].clear(); critical.open_recording(); recording=true; frame_owner=std::this_thread::get_id(); if(!build_stages)scene_owner.store(frame_owner,std::memory_order_relaxed); /* two build stages: the launch thread opens frames, stage A owns the scene */ guest.resources_open=true; guest.demand_valid=false; lap(7); return 0;
    }
    // Acquires the slot's swapchain image. begin_frame (can_resize) recreates the swapchain on
    // OUT_OF_DATE and retries once; end_frame cannot resize an open frame, so it marks the surface
    // dirty instead. 1 means the frame has no swapchain image.
    template<class SlotT> int acquire_frame_image(SlotT& slot,bool can_resize){
        if(!swapchain)return 0;
        // A present of the previous frame may still be in flight on its stage (present overlap): the swapchain's
        // acquire, exclusive-mode and present calls share queue_mutex.
        // Paced presents free images from another thread and need queue_mutex for it, so this must not wait for an
        // image while holding the mutex.
        auto acquire_locked=[&]{
            const bool paced_acquire=paced_presents();const uint64_t begin=present_clock();
            for(;;){
                VkResult acquired;{std::lock_guard exclusive(queue_mutex);acquired=reflex.host_call([&]{return vkAcquireNextImageKHR(device, swapchain, paced_acquire?0:UINT64_MAX, slot.acquired, VK_NULL_HANDLE, &image_index);});}
                if(!paced_acquire)return acquired;
                if(acquired!=VK_NOT_READY&&acquired!=VK_TIMEOUT){fg_note_wait(&FgLive::acquire_ms,begin);return acquired;}
                std::this_thread::yield();paced_wait_until(present_clock()+50000);
            }};
        {std::lock_guard exclusive(queue_mutex);try_acquire_exclusive(false);}
        VkResult result = acquire_locked();
        auto rebuild=[&]{uint32_t logical_w=sprite_w?sprite_w:extent.width,logical_h=sprite_h?sprite_h:extent.height;
            if(extent.width&&extent.height)resize_output(extent.width,extent.height,logical_w,logical_h,vsync);return !suspended&&swapchain;};
        if (result == VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT) {
            // The driver keeps the swapchain exclusive until it is released; without the release every later
            // acquire returned MODE_LOST and the frame froze. Release, try once to regain it, and otherwise
            // present windowed. A loss that survives the release drops the exclusive chain.
            exclusive_held = false;
            {std::lock_guard exclusive(queue_mutex);release_exclusive(true);try_acquire_exclusive(false);}
            result = acquire_locked();
            if (result == VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT) {
                exclusive_held = false; fall_back_from_exclusive();
                if(!can_resize)return 1;
                surface_dirty=false;if(!rebuild())return 1;
                result = acquire_locked();
                if(result!=VK_SUCCESS&&result!=VK_SUBOPTIMAL_KHR)return 1;
            }
        }
        if (result == VK_ERROR_OUT_OF_DATE_KHR) {
            if(!can_resize){surface_dirty=true;return 1;}
            if(!rebuild())return 1;
            result = acquire_locked();
            // A fresh swapchain at the surface's own extent should not be out of date. If an exclusive one is,
            // acquisition is what keeps invalidating it: rebuild once more without the exclusive chain.
            if(result==VK_ERROR_OUT_OF_DATE_KHR&&exclusive_swapchain){fall_back_from_exclusive();surface_dirty=false;if(!rebuild())return 1;result=acquire_locked();}
            if(result==VK_ERROR_OUT_OF_DATE_KHR||result==VK_ERROR_FULL_SCREEN_EXCLUSIVE_MODE_LOST_EXT)return 1;
        }
        if (result == VK_SUBOPTIMAL_KHR) surface_poll_due=true;
        if (result != VK_SUCCESS && result != VK_SUBOPTIMAL_KHR) check(result, "acquire swap image");
        return 0;
    }
    void begin_main_rendering(const SevkFrameInfo& frame,bool load=false) {
        auto& slot=slots[slot_index];
        VkExtent2D target = present_extent.width ? present_extent : extent;
        VkImage image = frame_decoupled ? decoupled.output[slot_index].handle : swapchain ? swap_images[image_index] : offscreen.handle;
        bool initialized = load || (frame_decoupled ? decoupled.initialized[slot_index]&&!present_cross_family() : swapchain ? image_initialized[image_index] : offscreen_initialized);
        barrier(slot.command, image, load ? VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL : initialized ? (frame_decoupled ? VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL : swapchain ? VK_IMAGE_LAYOUT_PRESENT_SRC_KHR : VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL) : VK_IMAGE_LAYOUT_UNDEFINED,
            VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            swapchain ? VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT : (initialized ? VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT : VK_PIPELINE_STAGE_2_NONE), initialized ? VK_ACCESS_2_MEMORY_WRITE_BIT : 0,
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT | VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
        barrier(slot.command, depth.handle, (load||depth_initialized) ? VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL : VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,
            VK_IMAGE_ASPECT_DEPTH_BIT, (load||depth_initialized) ? VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT : VK_PIPELINE_STAGE_2_NONE,
            (load||depth_initialized) ? VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT : 0,
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT, VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT | VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
        VkRenderingAttachmentInfo color{ VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO }; color.imageView = frame_decoupled ? decoupled.output[slot_index].view : swapchain ? swap_views[image_index] : offscreen.view;
        color.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL; color.loadOp = load ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR; color.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
        std::memcpy(color.clearValue.color.float32, frame.clear_color, 4 * sizeof(float));
        VkRenderingAttachmentInfo d{ VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO }; d.imageView = depth.view; d.imageLayout = VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;
        d.loadOp = load ? VK_ATTACHMENT_LOAD_OP_LOAD : VK_ATTACHMENT_LOAD_OP_CLEAR; d.storeOp = has_output_billboards() ? VK_ATTACHMENT_STORE_OP_STORE : VK_ATTACHMENT_STORE_OP_DONT_CARE; d.clearValue.depthStencil = { 0,0 };
        VkRenderingInfo rendering{ VK_STRUCTURE_TYPE_RENDERING_INFO }; rendering.renderArea = { {0,0},target }; rendering.layerCount = 1;
        rendering.colorAttachmentCount = 1; rendering.pColorAttachments = &color; rendering.pDepthAttachment = &d;
        vkCmdBeginRendering(slot.command, &rendering);
        vkCmdBindDescriptorSets(slot.command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 0, 1, &slot.descriptor, 0, nullptr);
        vkCmdBindDescriptorSets(slot.command,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline_layout,2,1,&shadow_descriptor,0,nullptr);
    }
    Texture& texture(uint64_t id) { auto i = textures.find(id); return i == textures.end() ? textures.at(0) : i->second; }
    void emit_mesh(const SevkDrawMesh& draw, int cascade=-1) {
        auto found = meshes.find(draw.mesh_id); if (found == meshes.end()) throw std::runtime_error("draw references missing mesh " + std::to_string(draw.mesh_id));
        auto& slot = slots[slot_index]; auto& mesh = found->second;
        MaterialKey key{{draw.texture_id,draw.normal_texture_id,draw.extensions_texture_id,draw.alpha_texture_id}};
        auto cached=slot.materials.find(key);VkDescriptorSet material{};
        if(cached!=slot.materials.end()) material=cached->second;
        else {
        material = allocate_set(texture_layout); slot.draw_descriptors.push_back(material); slot.materials.emplace(key,material);
        std::array<VkDescriptorImageInfo, 5> image_info{};
        image_info[0] = { VK_NULL_HANDLE,texture(draw.texture_id).image.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
        image_info[1] = { sampler,VK_NULL_HANDLE,VK_IMAGE_LAYOUT_UNDEFINED };
        image_info[2] = { VK_NULL_HANDLE,texture(draw.normal_texture_id).image.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
        image_info[3] = { VK_NULL_HANDLE,texture(draw.extensions_texture_id).image.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
        image_info[4] = { VK_NULL_HANDLE,texture(draw.alpha_texture_id).image.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
        std::array<VkWriteDescriptorSet, 5> writes{};
        for (uint32_t i = 0; i < 5; ++i) {
            writes[i].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET; writes[i].dstSet = material; writes[i].dstBinding = i; writes[i].descriptorCount = 1;
            writes[i].descriptorType = i == 1 ? VK_DESCRIPTOR_TYPE_SAMPLER : VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE; writes[i].pImageInfo = &image_info[i];
        }
        vkUpdateDescriptorSets(device, static_cast<uint32_t>(writes.size()), writes.data(), 0, nullptr);
        }
        vkCmdBindPipeline(slot.command, VK_PIPELINE_BIND_POINT_GRAPHICS, cascade>=0?shadow_pipeline:(draw.flags&256?skybox_pipeline:(draw.flags&2048?mesh_additive_top_pipeline:(draw.flags & 8 ? mesh_additive_pipeline : (draw.flags & 4 ? transparent_pipeline : mesh_pipeline)))));
        VkExtent2D target=cascade>=0?VkExtent2D{shadow_resolution,shadow_resolution}:(present_extent.width?present_extent:extent);
        VkViewport viewport{ 0,float(target.height),float(target.width),-float(target.height),0,1 }; vkCmdSetViewport(slot.command, 0, 1, &viewport);
        VkRect2D scissor{ {0,0},target }; vkCmdSetScissor(slot.command, 0, 1, &scissor);
        vkCmdBindDescriptorSets(slot.command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 1, 1, &material, 0, nullptr);
        MeshPush push{}; std::memcpy(push.world, draw.world, sizeof(push.world)); std::memcpy(push.tint, draw.tint, sizeof(push.tint));
        std::memcpy(push.hsv, draw.color_mask_hsv, sizeof(push.hsv)); push.dither = draw.dither; push.emissivity = draw.emissivity; push.flags = draw.flags;
        if (draw.normal_texture_id) push.flags |= 32;
        if (draw.extensions_texture_id) push.flags |= 64;
        if (draw.alpha_texture_id) push.flags |= 128;
        push.pad=cascade<0?0:static_cast<uint32_t>(cascade);
        vkCmdPushConstants(slot.command, pipeline_layout, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(push), &push);
        VkDeviceSize offset = 0; vkCmdBindVertexBuffers(slot.command, 0, 1, &mesh.vertices.handle, &offset); vkCmdBindIndexBuffer(slot.command, mesh.indices.handle, 0, VK_INDEX_TYPE_UINT32);
        vkCmdDrawIndexed(slot.command, mesh.index_count, 1, 0, 0, 0); if(cascade<0) ++stats.mesh_draws;
    }
    void draw_mesh(const SevkDrawMesh& draw) {
        if(!recording) throw std::runtime_error("mesh draw outside frame");
        if(!meshes.count(draw.mesh_id)) throw std::runtime_error("draw references missing mesh "+std::to_string(draw.mesh_id));
        frame_meshes.push_back(draw);
    }
    void emit_sprites(VkCommandBuffer command, VkExtent2D target, const SevkSprite* sprites, uint32_t count, VkPipeline standard, VkPipeline additive, VkPipeline premul, VkPipeline premul_additive, float logical_width = 0, float logical_height = 0, bool display_ui = false) {
        if (logical_width == 0) logical_width = float(target.width);
        if (logical_height == 0) logical_height = float(target.height);
        const double scale_x = double(target.width) / logical_width, scale_y = double(target.height) / logical_height;
        VkViewport viewport{ 0,0,float(target.width),float(target.height),0,1 }; vkCmdSetViewport(command, 0, 1, &viewport);
        // Consecutive sprites (HUD glyphs) mostly share scissor, pipeline and texture: only a change is recorded.
        VkRect2D bound_scissor{ {-1,-1},{0,0} }; VkPipeline bound_pipeline = VK_NULL_HANDLE; VkDescriptorSet bound_set = VK_NULL_HANDLE;
        for (uint32_t i = 0; i < count; ++i) {
            const auto& s = sprites[i]; if (s.destination[2] <= 0 || s.destination[3] <= 0) continue;
            VkRect2D scissor{ {0,0},target };
            if (s.clip[2] >= 0) {
                int64_t left = int64_t(std::clamp(double(s.clip[0]) * scale_x, 0.0, double(target.width)));
                int64_t top = int64_t(std::clamp(double(s.clip[1]) * scale_y, 0.0, double(target.height)));
                int64_t right = int64_t(std::clamp(double(int64_t(s.clip[0]) + s.clip[2]) * scale_x, double(left), double(target.width)));
                int64_t bottom = int64_t(std::clamp(double(int64_t(s.clip[1]) + s.clip[3]) * scale_y, double(top), double(target.height)));
                if (right <= left || bottom <= top) continue;
                scissor = { {int32_t(left),int32_t(top)},{uint32_t(right-left),uint32_t(bottom-top)} };
            }
            if (std::memcmp(&scissor, &bound_scissor, sizeof(scissor)) != 0) { vkCmdSetScissor(command, 0, 1, &scissor); bound_scissor = scissor; }
            VkPipeline pipeline = s.flags & 6 ? (s.flags & 1 ? premul_additive : premul) : (s.flags & 1 ? additive : standard);
            if (pipeline != bound_pipeline) { vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline); bound_pipeline = pipeline; }
            auto& image = texture(s.texture_id);
            if (image.sprite_descriptor != bound_set) { vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 1, 1, &image.sprite_descriptor, 0, nullptr); bound_set = image.sprite_descriptor; }
            SpritePush push{}; std::memcpy(push.rect, s.destination, sizeof(push.rect)); std::memcpy(push.uv, s.uv, sizeof(push.uv)); std::memcpy(push.color, s.color, sizeof(push.color));
            push.screen[0] = logical_width; push.screen[1] = logical_height; push.angle = s.angle_radians; push.flags=s.flags; std::memcpy(push.origin, s.origin, sizeof(push.origin));
            if (display_ui && hdr_active && hdr_ui[0] > 0.f) { push.hdr_ui[0] = hdr_ui[0]; push.hdr_ui[1] = hdr_ui[1]; push.hdr_ui[2] = hdr_ui[2]; push.hdr_ui[3] = 1.f; }
            vkCmdPushConstants(command, pipeline_layout, VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(push), &push);
            vkCmdDraw(command, 6, 1, 0, 0); ++stats.sprite_draws;
        }
    }
    // Stock MyLinesRenderer.Draw after the game scene: premultiplied blend, scene depth for DepthRead batches.
    void draw_lines(const SevkLineVertex* vertices, uint32_t count, uint32_t flags) {
        if (!recording) throw std::runtime_error("line draw outside frame");
        if ((!vertices && count) || (count & 1) || flags > 1) throw std::runtime_error("invalid line batch");
        auto& target = frame_lines[(flags & 1) ? 0 : 1];
        if (target.size() + count > 200000) throw std::runtime_error("line batch exceeds the stock debug-draw capacity");
        if (count) target.insert(target.end(), vertices, vertices + count);
    }
    void emit_lines(VkCommandBuffer command) {
        size_t total = frame_lines[0].size() + frame_lines[1].size(); if (!total || !line_pipelines[0]) return;
        auto& buffer = slots[slot_index].lines; world_buffer(buffer, total * sizeof(SevkLineVertex), VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
        std::memcpy(buffer.mapped, frame_lines[0].data(), frame_lines[0].size() * sizeof(SevkLineVertex));
        std::memcpy(static_cast<uint8_t*>(buffer.mapped) + frame_lines[0].size() * sizeof(SevkLineVertex), frame_lines[1].data(), frame_lines[1].size() * sizeof(SevkLineVertex));
        check(vmaFlushAllocation(allocator, buffer.memory, 0, VK_WHOLE_SIZE), "flush debug lines");
        VkExtent2D target = present_extent.width ? present_extent : extent;
        VkViewport viewport{ 0,float(target.height),float(target.width),-float(target.height),0,1 }; vkCmdSetViewport(command, 0, 1, &viewport);
        VkRect2D scissor{ {0,0},target }; vkCmdSetScissor(command, 0, 1, &scissor);
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline_layout, 0, 1, &slots[slot_index].descriptor, 0, nullptr);
        VkDeviceSize offset = 0; vkCmdBindVertexBuffers(command, 0, 1, &buffer.handle, &offset);
        uint32_t first = 0;
        for (uint32_t i = 0; i < 2; ++i) { uint32_t count = uint32_t(frame_lines[i].size()); if (!count) continue;
            vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, line_pipelines[i]); vkCmdDraw(command, count, 1, first, 0); first += count; debug_line_vertices += count; }
    }
    void draw_sprites(const SevkSprite* sprites, uint32_t count) {
        if (!recording) throw std::runtime_error("sprite draw outside frame");
        if(count) frame_sprites.insert(frame_sprites.end(),sprites,sprites+count);
    }
    bool offscreen_reuse=true;uint64_t offscreen_reuses{};bool parallel_pass_spots=true;
    void render_texture(uint64_t id, uint32_t width, uint32_t height, const float* clear, const SevkSprite* sprites, uint32_t count, float logical_width, float logical_height, bool generate_mips=false) {
        if (recording || !id || !width || !height || width > 16384 || height > 16384 || !clear || (!sprites && count) || count > 1000000)
            throw std::runtime_error("invalid offscreen render arguments");
        if (!std::isfinite(logical_width) || !std::isfinite(logical_height) || logical_width < 1 || logical_height < 1 || logical_width > 1000000 || logical_height > 1000000)
            throw std::runtime_error("invalid offscreen logical viewport");
        for (uint32_t i = 0; i < count; ++i) if (sprites[i].texture_id == id) throw std::runtime_error("offscreen feedback loop unsupported");
        uint32_t levels=generate_mips?std::bit_width(std::max(width,height)):1;
        // A same-sized re-render draws into the target it created before. Its view, descriptors, cached
        // materials and recipes stay valid, so nothing is replaced or invalidated. Earlier frames were
        // submitted first on the same queue; the barriers below wait for their sampling.
        // SE_VULKAN_OFFSCREEN_REUSE=0 creates a new image for every render.
        auto previous=textures.find(id);
        bool reuse=offscreen_reuse&&previous!=textures.end()&&previous->second.offscreen_width==width&&previous->second.offscreen_height==height&&previous->second.offscreen_levels==levels;
        Texture result=reuse?previous->second:Texture{};
        try {
            if(!reuse){
            auto usage=VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
            if(levels>1)usage|=VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
            result.image = make_image(width,height,VK_FORMAT_R8G8B8A8_SRGB,usage,VK_IMAGE_ASPECT_COLOR_BIT,levels);
            if(levels>1){
                VkImageViewCreateInfo view{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};view.image=result.image.handle;view.viewType=VK_IMAGE_VIEW_TYPE_2D;view.format=VK_FORMAT_R8G8B8A8_SRGB;view.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};
                check(vkCreateImageView(device,&view,nullptr,&result.attachment),"create LCD base-mip attachment");
            }
            }
            const VkImageLayout prior=reuse?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED;
            const VkPipelineStageFlags2 prior_stage=reuse?VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT:VK_PIPELINE_STAGE_2_NONE;
            const VkAccessFlags2 prior_access=reuse?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0;
            immediate([&](VkCommandBuffer command) {
                barrier(command,result.image.handle,prior,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                    prior_stage,prior_access,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
                VkRenderingAttachmentInfo attachment{ VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO }; attachment.imageView = result.attachment?result.attachment:result.image.view;
                attachment.imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL; attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR; attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
                std::memcpy(attachment.clearValue.color.float32,clear,4*sizeof(float));
                VkRenderingInfo rendering{ VK_STRUCTURE_TYPE_RENDERING_INFO }; rendering.renderArea = {{0,0},{width,height}}; rendering.layerCount = 1;
                rendering.colorAttachmentCount = 1; rendering.pColorAttachments = &attachment;
                vkCmdBeginRendering(command,&rendering); emit_sprites(command,{width,height},sprites,count,lcd_pipeline,lcd_additive_pipeline,lcd_premul_pipeline,lcd_premul_additive_pipeline,logical_width,logical_height); vkCmdEndRendering(command);
                if(levels>1){
                    barrier(command,result.image.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
                    for(uint32_t m=1;m<levels;++m){
                        VkImageMemoryBarrier2 b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};b.srcStageMask=prior_stage;b.srcAccessMask=prior_access;b.dstStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;b.dstAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;b.oldLayout=prior;b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;b.image=result.image.handle;b.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,m,1,0,1};VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&b;vkCmdPipelineBarrier2(command,&d);
                        VkImageBlit blit{};blit.srcSubresource={VK_IMAGE_ASPECT_COLOR_BIT,m-1,0,1};blit.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,m,0,1};blit.srcOffsets[1]={int32_t(std::max(1u,width>>(m-1))),int32_t(std::max(1u,height>>(m-1))),1};blit.dstOffsets[1]={int32_t(std::max(1u,width>>m)),int32_t(std::max(1u,height>>m)),1};vkCmdBlitImage(command,result.image.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,result.image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&blit,VK_FILTER_LINEAR);
                        b.srcStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;b.srcAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;b.dstAccessMask=VK_ACCESS_2_TRANSFER_READ_BIT;b.oldLayout=VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;vkCmdPipelineBarrier2(command,&d);
                    }
                    barrier(command,result.image.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT|VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,levels);
                }else barrier(command,result.image.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
            });
            if(reuse){++offscreen_reuses;if(world.shadow_alpha_textures.count(id))saved_shadows=false;return;}
            result.offscreen_width=width;result.offscreen_height=height;result.offscreen_levels=levels;
            texture_descriptors(result);
            // Material sets cache this image view. The replacement is retired with the
            // upload, which finishes before the next frame, so the old view must not be reused.
            if (auto old=textures.find(id);old!=textures.end()) { retired.push_back({next_completion,old->second,{}}); old->second=result; recycle_cached_texture(id); }
            else textures.emplace(id,result);
            stats.textures=textures.size(); collect();
        } catch (...) { if(batch_command)wait(next_completion);if(!reuse)destroy_texture(result); throw; }
    }
    // Ends the first half of the frame's commands and continues in a second buffer. Only between passes: bound state does
    // not carry over. The halves are submitted together unless a held real frame is presented between them.
    VkCommandBuffer split_frame(){
        auto& slot=slots[slot_index];check(vkEndCommandBuffer(slot.command),"end first half of frame command");std::swap(slot.command,slot.head);
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
        check(vkBeginCommandBuffer(slot.command,&begin),"begin second half of frame command");slot.split=true;return slot.command;
    }
    int end_frame() {
        critical_profile::Finish critical_finish{critical};
        critical_profile::Bind critical_owner(critical.record_owner());
        critical_profile::Scope critical_record(critical_profile::RecordOwner,true);
        if (!recording) { if (suspended) return 1; throw std::runtime_error("end_frame without begin_frame"); }
        const auto reflex_output=reflex_frame;
        sevk_reflex::OutputScope reflex_scope(this,reflex_output);
        sevk_reflex::MarkerRegion reflex_record(reflex,reflex_output,reflex_output.ordinal?8:2,reflex_output.ordinal?9:3);
        // Both synchronous and worker recording consume the submission's GPU
        // inputs before releasing the scene lock; screenshots can use either.
        if(build_stages&&world.current().queued)apply_opaque_reference_queued(world.active_submission);
        {auto settle=std::chrono::steady_clock::now();settle_cells();auto settled=std::chrono::steady_clock::now();release_recording_lock();
            if(tl_pipelined){launch_lap_us[2]+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(settled-settle).count());launch_lap_us[3]+=tl_since(settled);}
            record_count("off-lap settle cells us",std::chrono::duration<double,std::micro>(settled-settle).count());record_count("off-lap lock release us",std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-settled).count());}
        // Host guest callbacks run after BeginFrame and before EndFrame.
        // No guest resource has been referenced by this command buffer yet.
        // Close that allocation window before recording the world/guest draws.
        guest.resources_open=false;
        auto& slot = slots[slot_index];
        if(reflex_deferred_primary){VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
            check(vkBeginCommandBuffer(slot.command,&begin),"begin attributed frame command");frame_mark("frame begin");}
        auto record_at=std::chrono::steady_clock::now();if(tl_pipelined)tl_us[0]+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(record_at-tl_launch).count());
        frame_image_pending=deferred_acquire&&swapchain&&!frame_decoupled;
        if(tl_pipelined)tl_us[1]+=tl_since(record_at);auto acquired_at=std::chrono::steady_clock::now();
        auto perf_stamp=std::chrono::steady_clock::now();
        auto perf_take=[&](){auto now=std::chrono::steady_clock::now();auto us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(now-perf_stamp).count());perf_stamp=now;return us;};
        // Full GPU frame timing starts before resident preparation, not after
        // its dispatches/barriers; otherwise preparation stalls are invisible.
        if(world.current().queued&&timing_pool){vkCmdResetQueryPool(slot.command,timing_pool,slot_index*2,2);vkCmdWriteTimestamp2(slot.command,VK_PIPELINE_STAGE_2_TOP_OF_PIPE_BIT,timing_pool,slot_index*2);}
        if(guest.has_global_clear)guest_replay(slot.command,0);
        if(opaque_stock.ready&&!world.current().queued)prepare_opaque_reference(slot.command);
        ngx_apply_scale();
        fsr_apply_scale();
        upscaler_apply_scale();
        output_extent = present_extent.width ? present_extent : extent;
        display_state.upscale_ready = false;
        if(!world.current().queued)upscale_written.store(false,std::memory_order_release); // no world frame, no upscale
        post.after_tonemap = nullptr; post.display_graded = false;
        // The world may render below the selected mode. The swapchain image stays
        // present_extent, and the following pass stretches the world across it.
        if(world.current().queued){auto saved_output=extent;
            // The queued Frame owns the world size it was built for; render_fraction (just refreshed from the live
            // upscaler request) reaches the snapshot and the next stage A resolves the new size.
            extent=world_render_extent(output_extent);
            resolution_stats.width=extent.width;resolution_stats.height=extent.height;resolution_stats.output_width=output_extent.width;resolution_stats.output_height=output_extent.height;resolution_stats.fraction=render_fraction;
            try{render_world();}catch(...){extent=saved_output;throw;}extent=saved_output;
        }else {frame_mark("menu shadows");render_shadows();}
        guest.depth_configured=false;far_sun.configured=false;
        if(world.current().queued)prepare_display(slot.command);
        if(!opaque_stock.ready)prepare_opaque_reference(slot.command);
        record_opaque_reference_depths(slot.command);
        extent = output_extent;
        bool picture_taken=false;
        if(capture_requested&&picture.kind==SEVK_PICTURE_ENLARGED)picture_taken=picture_copy_enlarged(slot.command,world.slots[slot_index]);
        // Guest passes own dynamic-rendering scopes. AfterUpscale must finish
        // before the swapchain scope used by composition and sprites begins.
        ensure_frame_image();
        if(world.current().queued)guest_replay(slot.command,6);
        display_state.generated_index=UINT32_MAX;display_run_warp(slot.command);
        perf_take();frame_mark("swapchain pass");
        if(target_ready){
        begin_main_rendering(*static_cast<SevkFrameInfo*>(slot.uniform.mapped));
        if(world.current().queued) compose_world();
        record_opaque_reference(slot.command);
        frame_mark("meshes");for(const auto& draw:frame_meshes) emit_mesh(draw);
        frame_mark("debug lines");emit_lines(slot.command);
        if(world.current().queued && has_output_billboards()){prepare_output_billboard_depth(slot.command);begin_main_rendering(*static_cast<SevkFrameInfo*>(slot.uniform.mapped),true);render_output_billboards(slot.command,world.slots[slot_index]);}
        if(capture_requested&&picture.kind==SEVK_PICTURE_WORLD){
            if(!readback_supported) throw std::runtime_error("surface does not support transfer-source capture");
            vkCmdEndRendering(slot.command);
            picture_copy(slot.command,frame_decoupled?decoupled.output[slot_index].handle:swapchain?swap_images[image_index]:offscreen.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,extent.width,extent.height,color_format==VK_FORMAT_R16G16B16A16_SFLOAT?8:4);
            begin_main_rendering(*static_cast<SevkFrameInfo*>(slot.uniform.mapped),true);picture_taken=true;
        }
        performance.compose_us=perf_take();frame_mark("sprites");emit_sprites(slot.command,output_extent,frame_sprites.data(),static_cast<uint32_t>(frame_sprites.size()),sprite_pipeline,additive_pipeline,sprite_premul_pipeline,sprite_premul_additive_pipeline,sprite_w?float(sprite_w):float(output_extent.width),sprite_h?float(sprite_h):float(output_extent.height),true);
        vkCmdEndRendering(slot.command);
        if(display_state.generated_index!=UINT32_MAX){frame_mark("generated frame");auto generated_output=reflex_output;generated_output.ordinal=UINT64_MAX;sevk_reflex::MarkerRegion generated_record(reflex,generated_output,8,9);record_generated_color(slot.command,display_state.generated_index);}
        }
        performance.sprite_us=perf_take();
        if(capture_requested&&target_ready&&!picture.kind) {
            if(!readback_supported) throw std::runtime_error("surface does not support transfer-source capture");
            wait(capture_completion);
            const uint64_t capture_bytes=uint64_t(extent.width)*extent.height*(color_format==VK_FORMAT_R16G16B16A16_SFLOAT?8:4);if(capture.handle&&capture.bytes!=capture_bytes)destroy_buffer(capture);
            if(!capture.handle) capture=make_buffer(capture_bytes,VK_BUFFER_USAGE_TRANSFER_DST_BIT,true);
            VkImage image=frame_decoupled?decoupled.output[slot_index].handle:swapchain?swap_images[image_index]:offscreen.handle;
            barrier(slot.command,image,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
            VkBufferImageCopy copy{};copy.imageSubresource={VK_IMAGE_ASPECT_COLOR_BIT,0,0,1};copy.imageExtent={extent.width,extent.height,1};
            vkCmdCopyImageToBuffer(slot.command,image,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,capture.handle,1,&copy);
            barrier(slot.command,image,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,
                VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
            VkBufferMemoryBarrier2 host{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2};host.srcStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;host.srcAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;
            host.dstStageMask=VK_PIPELINE_STAGE_2_HOST_BIT;host.dstAccessMask=VK_ACCESS_2_HOST_READ_BIT;host.buffer=capture.handle;host.size=VK_WHOLE_SIZE;
            host.srcQueueFamilyIndex=host.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;
            VkDependencyInfo dependency{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};dependency.bufferMemoryBarrierCount=1;dependency.pBufferMemoryBarriers=&host;
            vkCmdPipelineBarrier2(slot.command,&dependency);
        }
        if (frame_decoupled&&target_ready&&present_cross_family()) {
            // Release to the present family; the copy acquires it with the same layouts.
            VkImageMemoryBarrier2 b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};b.srcStageMask=VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT;b.srcAccessMask=VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT;
            b.oldLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;b.srcQueueFamilyIndex=queue_family;b.dstQueueFamilyIndex=present_family;
            b.image=decoupled.output[slot_index].handle;b.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&b;vkCmdPipelineBarrier2(slot.command,&d);
        } else if (frame_decoupled&&target_ready) barrier(slot.command, decoupled.output[slot_index].handle, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT, VK_PIPELINE_STAGE_2_NONE, 0);
        else if (swapchain&&target_ready) barrier(slot.command, swap_images[image_index], VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_PRESENT_SRC_KHR, VK_IMAGE_ASPECT_COLOR_BIT,
            VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT, VK_PIPELINE_STAGE_2_NONE, 0);
        if(world.current().queued&&timing_pool){vkCmdWriteTimestamp2(slot.command,VK_PIPELINE_STAGE_2_BOTTOM_OF_PIPE_BIT,timing_pool,slot_index*2+1);timing_valid[slot_index]=true;}
        frame_mark("frame end");auto tail_at=std::chrono::steady_clock::now();auto tail=[&](const char* name){auto now=std::chrono::steady_clock::now();record_count(name,std::chrono::duration<double,std::micro>(now-tail_at).count());tail_at=now;};if(profile_label_open){vkCmdEndDebugUtilsLabelEXT(slot.command);profile_label_open=false;}
        check(vkEndCommandBuffer(slot.command), "end frame command");reflex_record.close(); recording = false; frame_owner = {};
        guest.passes.clear();guest.has_early_owned=guest.has_global_clear=guest.has_solid=guest.has_simulation=false;tenant_end_frame(); // Frame packets never replay implicitly in a later frame.
        performance.finish_us=perf_take();
        VkCommandBufferSubmitInfo command{ VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO }; command.commandBuffer = slot.command;
        VkSemaphoreSubmitInfo acquired{ VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO }; acquired.semaphore = slot.acquired; acquired.stageMask = VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT;
        std::array<VkSemaphoreSubmitInfo, 3> signals{};
        for (auto& signal : signals) signal.sType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO;
        slot.completion = ++next_completion; gpu_pass_submitted(slot_index,slot.completion); signals[0].semaphore = timeline; signals[0].value = slot.completion; signals[0].stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
        // Separate submits are not ordered. The frame samples images whose layout
        // transition is in the upload batch, so it waits on that timeline value.
        std::array<VkSemaphoreSubmitInfo,3> waits{}; uint32_t wait_count=0;
        if(swapchain&&target_ready&&!frame_decoupled)waits[wait_count++]=acquired;
        const uint32_t generated_index=display_state.generated_index;display_state.generated_index=UINT32_MAX;
        if(generated_index!=UINT32_MAX){waits[wait_count]=acquired;waits[wait_count++].semaphore=display_state.acquire[slot_index];}
        // The previous copy out of this slot's output image must finish before the frame overwrites it. A CPU wait,
        // not a GPU wait-before-signal: the driver's present on the second queue waits for the frame queue to progress,
        // so a frame blocked on a copy the worker has not submitted yet deadlocked (C1). The copy ran a frame ago.
        tail("tail end commands us");if(frame_decoupled&&decoupled.slot_value[slot_index]&&decoupled_copied.load(std::memory_order_acquire)<decoupled.slot_value[slot_index]){render_wait_stage=4;wait_timeline(decoupled.timeline,decoupled.slot_value[slot_index],"wait for output slot copy");render_wait_stage=0;}
        uint64_t upload_wait=0;if(upload_fence && upload_fence<slot.completion){upload_wait=upload_fence;waits[wait_count].sType=VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO;waits[wait_count].semaphore=timeline;waits[wait_count].value=upload_wait;waits[wait_count].stageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;++wait_count;}
        VkSubmitInfo2 submit{ VK_STRUCTURE_TYPE_SUBMIT_INFO_2 }; submit.commandBufferInfoCount = 1; submit.pCommandBufferInfos = &command;
        submit.signalSemaphoreInfoCount = 1; submit.pSignalSemaphoreInfos = signals.data();
        if(wait_count){submit.waitSemaphoreInfoCount=wait_count;submit.pWaitSemaphoreInfos=waits.data();}
        if (swapchain&&target_ready&&!frame_decoupled) { signals[1].semaphore = present_semaphores[image_index];
            signals[1].stageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT; submit.signalSemaphoreInfoCount = 2;
            if(generated_index!=UINT32_MAX){signals[2].semaphore=present_semaphores[generated_index];signals[2].stageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;submit.signalSemaphoreInfoCount=3;} }
        bool async_frame=async_submit_active();VkResult result=VK_SUCCESS;
        record_count("async frame submit active",async_frame?1.0:0.0);
        std::vector<VkSemaphoreSubmitInfo> async_waits(waits.begin(),waits.begin()+wait_count),async_signals(signals.begin(),signals.begin()+submit.signalSemaphoreInfoCount);
        bool head_submitted=false;std::function<VkResult()> second_half;
        tail("tail copy wait us");if(async_frame){raise_submit_error();if(!target_ready)submit_frame_async(slot.command,std::move(async_waits),std::move(async_signals),{},true);}else{
            if(!frame_decoupled&&!paced_presents()&&(!overlap_present()||present_overlap_mode<2))join_present();
            std::array<VkCommandBufferSubmitInfo,2> halves{command,command};halves[0].commandBuffer=slot.head;
            head_submitted=false;
            if(paced_presents())head_submitted=release_held([&](VkSemaphore semaphore,uint64_t value){
                // Only the upload wait belongs to this half; swapchain images are first used in the second.
                VkSemaphoreSubmitInfo signal{VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO};signal.semaphore=semaphore;signal.value=value;signal.stageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
                VkSubmitInfo2 first{VK_STRUCTURE_TYPE_SUBMIT_INFO_2};first.commandBufferInfoCount=1;first.pCommandBufferInfos=halves.data();first.signalSemaphoreInfoCount=1;first.pSignalSemaphoreInfos=&signal;
                if(upload_wait){first.waitSemaphoreInfoCount=1;first.pWaitSemaphoreInfos=&waits[wait_count-1];}
                check_gpu(reflex_submit(queue,first,reflex_output),"submit first half of rendered frame");
            },slot.split);
            if(slot.split&&!head_submitted){submit.commandBufferInfoCount=2;submit.pCommandBufferInfos=halves.data();}
            tail("tail present join us");
            // The second half follows the real frame's present, which waits for the first: the worker submits it.
            if(!head_submitted)result = reflex_submit(queue,submit,reflex_output);
            else second_half=[this,waits=async_waits,signals=async_signals,buffer=slot.command,reflex_output,completion=slot.completion]{
                VkCommandBufferSubmitInfo info{VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO};info.commandBuffer=buffer;
                VkSubmitInfo2 half{VK_STRUCTURE_TYPE_SUBMIT_INFO_2};half.commandBufferInfoCount=1;half.pCommandBufferInfos=&info;
                half.waitSemaphoreInfoCount=uint32_t(waits.size());half.pWaitSemaphoreInfos=waits.data();half.signalSemaphoreInfoCount=uint32_t(signals.size());half.pSignalSemaphoreInfos=signals.data();
                VkResult submitted=reflex_submit(queue,half,reflex_output,"second half");
                // Nothing else will signal this value, and the recording thread waits for it before the error reaches it.
                if(submitted!=VK_SUCCESS){VkSemaphoreSignalInfo signal{VK_STRUCTURE_TYPE_SEMAPHORE_SIGNAL_INFO};signal.semaphore=timeline;signal.value=completion;vkSignalSemaphore(device,&signal);}
                return submitted;};}tail("tail submit us");if(tl_pipelined){tl_us[2]+=tl_since(acquired_at);++tl_frames;}tl_submit[slot_index]=std::chrono::steady_clock::now();tl_post_at=tl_submit[slot_index];
        performance.submit_us=perf_take();
        check_gpu(result, "submit rendered frame"); if(upload_wait)upload_fence=0; if(!async_frame)++accepted_direct_frames; ++stats.submitted_frames;critical_finish.submitted=true;
        if(capture_requested) {if(!picture.kind||picture_taken){capture_completion=slot.completion;capture_valid=true;}else capture_valid=false;capture_requested=false;}
        depth_initialized = true; if(target_ready){last_image_valid = true; last_image_index = image_index;}
        if (frame_decoupled&&target_ready) {
            std::function<PresentResult()> present_task;
            decoupled.initialized[slot_index]=true;uint64_t copy_value=++decoupled.value;decoupled.slot_value[slot_index]=copy_value;
            uint64_t gate=present_gate&&tl_pipelined?launches.load()+2:0;
            present_task=[this,source=decoupled.output[slot_index].handle,size=decoupled.size,chain=swapchain,frame_value=slot.completion,copy_value,gate,reflex_output]()->PresentResult{
                uint32_t k=decoupled.ring++%uint32_t(decoupled.commands.size());
                auto wait_copy=[&](uint64_t value){if(!value)return;VkSemaphoreWaitInfo w{VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO};w.semaphoreCount=1;w.pSemaphores=&decoupled.timeline;w.pValues=&value;vkWaitSemaphores(device,&w,UINT64_MAX);};
                uint64_t t0=present_clock();decoupled_stage=1;wait_copy(decoupled.command_done[k]);
                decoupled_stage=2;uint64_t t1=present_clock();uint32_t index=0;VkResult acquired=reflex.host_call([&]{return vkAcquireNextImageKHR(device,chain,UINT64_MAX,decoupled.acquire[k],VK_NULL_HANDLE,&index);});uint64_t t2=present_clock();worker_ns[0]+=t1-t0;worker_ns[1]+=t2-t1;
                bool ok=acquired==VK_SUCCESS||acquired==VK_SUBOPTIMAL_KHR;VkCommandBuffer cmd=decoupled.commands[k];
                if(ok){check(vkResetCommandBuffer(cmd,0),"reset present copy");VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;check(vkBeginCommandBuffer(cmd,&begin),"begin present copy");
                    // The acquire's source stage matches the frame-timeline wait (TRANSFER), so its layout transition chains after the release.
                    if(present_cross_family()){VkImageMemoryBarrier2 b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};b.srcStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;b.dstStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;b.dstAccessMask=VK_ACCESS_2_TRANSFER_READ_BIT;
                        b.oldLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;b.srcQueueFamilyIndex=queue_family;b.dstQueueFamilyIndex=present_family;
                        b.image=source;b.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&b;vkCmdPipelineBarrier2(cmd,&d);}
                    barrier(cmd,swap_images[index],VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
                    VkImageCopy region{};region.srcSubresource=region.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,0,0,1};region.extent={size.width,size.height,1};
                    vkCmdCopyImage(cmd,source,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,swap_images[index],VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&region);
                    barrier(cmd,swap_images[index],VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_PRESENT_SRC_KHR,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_NONE,0);
                    check(vkEndCommandBuffer(cmd),"end present copy");}
                // The copy waits for the frame; on a failed acquire the submit still signals, so the next frame's wait holds.
                std::array<VkSemaphoreSubmitInfo,2> waits{};waits[0]={VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO};waits[0].semaphore=timeline;waits[0].value=frame_value;waits[0].stageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;
                if(ok){waits[1]={VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO};waits[1].semaphore=decoupled.acquire[k];waits[1].stageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;}
                std::array<VkSemaphoreSubmitInfo,2> signals{};signals[0]={VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO};signals[0].semaphore=decoupled.timeline;signals[0].value=copy_value;signals[0].stageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
                if(ok){signals[1]={VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO};signals[1].semaphore=present_semaphores[index];signals[1].stageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;}
                VkCommandBufferSubmitInfo command{VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO};command.commandBuffer=cmd;
                VkSubmitInfo2 copy{VK_STRUCTURE_TYPE_SUBMIT_INFO_2};copy.waitSemaphoreInfoCount=ok?2u:1u;copy.pWaitSemaphoreInfos=waits.data();copy.commandBufferInfoCount=ok?1u:0u;copy.pCommandBufferInfos=&command;copy.signalSemaphoreInfoCount=ok?2u:1u;copy.pSignalSemaphoreInfos=signals.data();
                decoupled_stage=3;VkResult submitted=reflex_submit(present_queue,copy,reflex_output,"copy");decoupled.command_done[k]=copy_value;
                if(submitted!=VK_SUCCESS){uint64_t now=present_clock();return PresentResult{submitted,now,now};}
                if(!ok){uint64_t now=present_clock();return PresentResult{acquired,now,now};}
                // As in the direct path, present only once the copy completed, so the present call stays short.
                uint64_t t3=present_clock();worker_ns[2]+=t3-t2;decoupled_stage=4;if(present_after_gpu){wait_copy(copy_value);decoupled_copied.store(copy_value,std::memory_order_release);}wait_present_gate(gate);decoupled_stage=5;uint64_t t4=present_clock();worker_ns[3]+=t4-t3;
                VkPresentInfoKHR present{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};present.waitSemaphoreCount=1;present.pWaitSemaphores=&present_semaphores[index];present.swapchainCount=1;present.pSwapchains=&chain;present.pImageIndices=&index;
                uint64_t begin=present_clock();uint64_t cycles_before=thread_cycles();VkResult status=reflex_present(present_queue,present,reflex_output);decoupled_stage=6;worker_ns[4]+=present_clock()-begin;worker_ns[5]+=uint64_t(double(thread_cycles()-cycles_before)/3.6);++worker_tasks;if(status==VK_SUCCESS&&acquired==VK_SUBOPTIMAL_KHR)status=VK_SUBOPTIMAL_KHR;return PresentResult{status,begin,present_clock()};};
            if(async_frame)submit_frame_async(slot.command,std::move(async_waits),std::move(async_signals),std::move(present_task),true);else enqueue_decoupled(std::move(present_task));
        } else if (swapchain&&target_ready) {
            image_initialized[image_index] = true;
            if(generated_index!=UINT32_MAX)image_initialized[generated_index]=true;
            // One immutable task owns the queue until joined before any other
            // queue operation. Per-image semaphore reuse still follows acquire.
            // Present after GPU completion (SE_VULKAN_PRESENT_AFTER_GPU=0 presents at once): vkQueuePresentKHR blocks
            // until the frame's rendering finishes and holds a driver lock meanwhile, which stalled every Vulkan call
            // the render thread made in begin_frame (surface query, timeline wait). Waiting on the timeline first
            // keeps the present call short; the image still presents once rendering completes.
            uint64_t present_after=present_after_gpu?slot.completion:0;
            auto submit_present=[this,present_queue=queue,chain=swapchain,index=image_index,semaphore=present_semaphores[image_index],present_after,dev=device,line=timeline,reflex_output](){
                uint64_t wait_begin=present_clock();if(present_after){VkSemaphoreWaitInfo w{VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO};w.semaphoreCount=1;w.pSemaphores=&line;w.pValues=&present_after;vkWaitSemaphores(dev,&w,UINT64_MAX);}
                VkPresentInfoKHR present{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};present.waitSemaphoreCount=1;present.pWaitSemaphores=&semaphore;present.swapchainCount=1;present.pSwapchains=&chain;present.pImageIndices=&index;
                uint64_t begin=present_clock();VkResult status=reflex_present(present_queue,present,reflex_output);return PresentResult{status,begin,present_clock(),wait_begin};
            };
            if(paced_presents())enqueue_paced(slot.completion,image_index,generated_index!=UINT32_MAX?GeneratedPresent{generated_index,present_semaphores[generated_index]}:GeneratedPresent{},reflex_output,std::move(second_half));
            else if(async_present){if(present_pending)join_present();present_pending=true;present_stage.start([this,submit_present]{present_result=submit_present();});}else accept_present(submit_present());
        } else if(!swapchain) offscreen_initialized = true;
        tail("tail present enqueue us");performance.present_us=perf_take();tl_post(0);
        tl_post(1);
        fg_note_game();
        fg_publish();tl_post(2);
        tail("tail generated and fg us");slot_index = (slot_index + 1) % slots.size(); return suspended ? 1 : 0;
    }
    void retire_world_mesh(uint64_t id){auto it=world.meshes.find(id);if(it!=world.meshes.end()){retired.push_back({next_completion,{},it->second});world.meshes.erase(it);++world_mesh_revision;}}
    // A mesh the published GPU scene still lists stays until a publication drops it: recording validates and binds the
    // whole list. A model replaced by its owner (ForceReload) is released before the next Build removes its actor.
    bool hold_listed_mesh(uint64_t id){
        auto& s=opaque_stock;if(!s.ready||!s.geometry_ids.contains(id))return false;auto it=world.meshes.find(id);if(it==world.meshes.end())return false;
        uint64_t bytes=it->second.vertices.bytes+uint64_t(it->second.index_count)*4;if(s.held.emplace(id,bytes).second)s.held_bytes+=bytes;return true;
    }
    // An id uploaded again is live again.
    void unhold_mesh(uint64_t id){auto& s=opaque_stock;auto it=s.held.find(id);if(it!=s.held.end()){s.held_bytes-=it->second;s.held.erase(it);}}
    void release_held_meshes(){
        auto& s=opaque_stock;
        for(auto it=s.held.begin();it!=s.held.end();)if(s.ready&&s.geometry_ids.contains(it->first))++it;else{retire_world_mesh(it->first);s.held_bytes-=it->second;it=s.held.erase(it);}
        s.held_floor=s.held_bytes;
    }
    void remove(uint32_t kind, uint64_t id) {
        if (recording) throw std::runtime_error("resource removal must precede begin_frame");
        if (!id || kind > 7) throw std::runtime_error("invalid resource kind/id");
        invalidate_world_recipes(kind,id,kind==3);
        if (kind == 0) { {std::lock_guard s(stream_mutex);pending_streams.erase(id);} auto it = textures.find(id); if (it != textures.end()) { retired.push_back({ next_completion,it->second,{} }); textures.erase(it); ++texture_removals; recycle_cached_texture(id); } }
        else if(kind == 1) { auto it = meshes.find(id); if (it != meshes.end()) { retired.push_back({ next_completion,{},it->second }); meshes.erase(it); } }
        else if(kind==2) { auto it = stock.meshes.find(id); if (it != stock.meshes.end()) { retired.push_back({ next_completion,{},it->second }); stock.meshes.erase(it); } }
        else if(kind==3) { if(!hold_listed_mesh(id))retire_world_mesh(id); }
        else if(kind==5){auto it=world.arrays.find(id);if(it!=world.arrays.end()){Texture t{};t.image=it->second;retired.push_back({next_completion,t,{}});world.arrays.erase(it);recycle_cached_array(id);}}
        else if(kind==7){auto it=environment.luts.find(id);if(it!=environment.luts.end()){Texture t{};t.image=it->second.image;retired.push_back({next_completion,t,{}});environment.luts.erase(it);}}
        else if(kind==6){voxel_bindless_release(id);auto it=world.voxel_materials.find(id);if(it!=world.voxel_materials.end()){Mesh m{};m.vertices=it->second.constants;retired.push_back({next_completion,{},m});world.voxel_materials.erase(it);recycle_cached_voxel(id);}}
        else {auto it=world.cubes.find(id);if(it!=world.cubes.end()){Texture t{};t.image=it->second;retired.push_back({next_completion,t,{}});world.cubes.erase(it);if(world.skybox==id)world.skybox=0;if(world.probe_skybox==id)world.probe_skybox=0;}}
        stats.textures = textures.size(); stats.meshes = meshes.size(); collect();
    }
    void readback(void* data, uint64_t bytes) {
        if (recording || !last_image_valid || !readback_supported || !data || bytes != uint64_t(extent.width) * extent.height * 4)
            throw std::runtime_error("readback requires a completed frame and exact RGBA8 buffer for "+std::to_string(extent.width)+"x"+std::to_string(extent.height));
        if(capture_valid&&!picture.kind) {
            wait(capture_completion);check(vmaInvalidateAllocation(allocator,capture.memory,0,capture.bytes),"invalidate presentation capture");
            if(color_format==VK_FORMAT_R16G16B16A16_SFLOAT)sevk::capture_scrgb_rgba8(static_cast<const uint16_t*>(capture.mapped),static_cast<uint8_t*>(data),bytes/4);
            else std::memcpy(data,capture.mapped,static_cast<size_t>(bytes));
            if(color_format==VK_FORMAT_B8G8R8A8_UNORM || color_format==VK_FORMAT_B8G8R8A8_SRGB) {auto* pixels=static_cast<uint8_t*>(data);for(uint64_t i=0;i<bytes;i+=4) std::swap(pixels[i],pixels[i+2]);}
            capture_valid=false;return;
        }
        // Presentation owns acquired swapchain images after end_frame. Readback is
        // deliberately restricted to the offscreen path until capture-before-present exists.
        if (swapchain) throw std::runtime_error("swapchain capture pending; offscreen readback available");
        wait(next_completion);
        Buffer staging = make_buffer(bytes, VK_BUFFER_USAGE_TRANSFER_DST_BIT, true);
        try {
            immediate([&](VkCommandBuffer cmd) {
                barrier(cmd, offscreen.handle, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT, VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT);
                VkBufferImageCopy copy{}; copy.imageSubresource = { VK_IMAGE_ASPECT_COLOR_BIT,0,0,1 }; copy.imageExtent = { extent.width,extent.height,1 };
                vkCmdCopyImageToBuffer(cmd, offscreen.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, staging.handle, 1, &copy);
                barrier(cmd, offscreen.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_ASPECT_COLOR_BIT,
                    VK_PIPELINE_STAGE_2_TRANSFER_BIT, VK_ACCESS_2_TRANSFER_READ_BIT, VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT, VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
            });
            check(vmaInvalidateAllocation(allocator, staging.memory, 0, bytes), "invalidate readback"); std::memcpy(data, staging.mapped, static_cast<size_t>(bytes));
        } catch (...) { destroy_buffer(staging); throw; }
        destroy_buffer(staging);
    }
    #include "stock_gbuffer.inc"
    #include "world_pipeline.inc"
    #include "guest.inc"
    #include "far_sun.inc"
    #include "tenant.inc"
    #include "stage_bindings.inc"
    #include "display.inc"
    #include "jitter.inc"
    #include "display_info.inc"
    #include "picture.inc"
    #include "ngx.inc"
    #include "fsr.inc"
    #include "upscaler.inc"
    #include "voxel_resources.inc"
    #include "environment.inc"
    #include "flares.inc"
    #include "shading_rate.inc"
#include "decals.inc"
#include "particles.inc"
#include "transparency.inc"
#include "native_pass_render.inc"
#include "object_motion.inc"
#include "gbuffer_attach.inc"
#include "indexed_attach.inc"
#include "indexed_motion.inc"
#include "world_render.inc"
#include "world_recipes.inc"
#include "old_cells.inc"
#include "voxel_cells.inc"
#include "world_models.inc"
#include "light_tiles.inc"
#include "lighting_generations.inc"
#include "environment_generations.inc"
#include "foliage_generations.inc"
#include "decal_generations.inc"
#include "transparent_generations.inc"
#include "billboard_generations.inc"
#include "probe_generations.inc"
#include "particle_generations.inc"
#include "shadow_generations.inc"
#include "oit_generations.inc"
#include "geometry_generations.inc"
#include "extended_geometry_generations.inc"
#include "gbuffer_velocity.inc"
#include "gpu_owner_production.inc"
#include "postprocess.inc"
#include "hbao.inc"
#include "probes.inc"
#include "stock_shadows.inc"
#include "shadow_usage.inc"
#include "shadow_readback.inc"
#include "highlights.inc"
#include "spots.inc"
#include "occlusion.inc"
#include "ray.inc"
#include "gpu_opaque_reference.inc"
#include "gpu_opaque_stock.inc"
#include "gpu_opaque_resident.inc"
    void cleanup() noexcept {
        critical.detach();
        try{join_present(false,false);}catch(...){}
        try{join_cells_emit();}catch(...){}
        settle_old_main_ahead();retire_job.join();csm_job.join();csm_copy_pending=false;try{new_main_job.wait();}catch(...){}new_main_pending=false;
        try{cells_join();}catch(...){}
        try{join_present(false,false);}catch(...){}
        // Do not enqueue an open batch after terminal failure or after the workers stop.
        try{if(!submit_error.load())end_uploads();}catch(...){}
        try{join_present(false,false);}catch(...){}stop_submits();stop_decoupled();stop_paced();
        if(submit_error.load()){batch_command={};batching_uploads=false;}
        if (device) {
            vkDeviceWaitIdle(device);
            cleanup_ngx();
            cleanup_fsr();
            for(auto& item:retired){destroy_texture(item.texture);destroy_mesh(item.mesh);}retired.clear();
            for(auto& item:retired_views)vkDestroyImageView(device,item.second,nullptr);retired_views.clear();
            if(timing_pool)vkDestroyQueryPool(device,timing_pool,nullptr);
            if(gpu_pass.pool)vkDestroyQueryPool(device,gpu_pass.pool,nullptr);if(gpu_pass.stats)vkDestroyQueryPool(device,gpu_pass.stats,nullptr);
            cleanup_stock();
            cleanup_occlusion();cleanup_spot_copy();for(auto& image:spots.images)destroy_image(image);for(auto& image:spots.frozen)destroy_image(image);cleanup_highlights();cleanup_jitter();cleanup_shadow_usage();cleanup_stock_shadows();cleanup_probes();cleanup_hbao();cleanup_postprocess();cleanup_flares();cleanup_shading_rate();cleanup_display();cleanup_decals();cleanup_particles();cleanup_transparency();cleanup_environment();
            cleanup_guest();
            cleanup_tenant();cleanup_far_sun();
            cleanup_ray();
            cleanup_opaque_reference();
            cleanup_opaque_stock();
            cleanup_world();
            cleanup_uploads();
            if (pipeline_cache && !cache_directory.empty() && !device_lost) {
                try {
                    size_t size = 0; if (vkGetPipelineCacheData(device, pipeline_cache, &size, nullptr) == VK_SUCCESS && size < 64 * 1024 * 1024) {
                        std::vector<char> bytes(size); if (vkGetPipelineCacheData(device, pipeline_cache, &size, bytes.data()) == VK_SUCCESS) {
                            std::filesystem::create_directories(cache_directory);
                            auto path = std::filesystem::path(cache_directory) / "pipeline-v1.cache", temp = path; temp += ".tmp";
                            { std::ofstream stream(temp, std::ios::binary); stream.write(bytes.data(), size); }
                            std::error_code ignored; std::filesystem::remove(path, ignored); std::filesystem::rename(temp, path, ignored);
                        }
                    }
                } catch (...) {}
            }
            for (auto& item : textures) destroy_texture(item.second);
            for (auto& item : meshes) destroy_mesh(item.second);
            for (auto& item : retired) { destroy_texture(item.texture); destroy_mesh(item.mesh); }
            if (allocator) destroy_targets(true);
            for (auto& line : line_pipelines) if (line) vkDestroyPipeline(device, line, nullptr);
            for (auto& slot : slots) { if (allocator) { destroy_buffer(slot.uniform); destroy_buffer(slot.lines); } if (slot.acquired) vkDestroySemaphore(device, slot.acquired, nullptr); if (slot.pool) vkDestroyCommandPool(device, slot.pool, nullptr); }
            if (sprite_pipeline) vkDestroyPipeline(device, sprite_pipeline, nullptr);
            if (additive_pipeline) vkDestroyPipeline(device, additive_pipeline, nullptr);
            if (sprite_premul_pipeline) vkDestroyPipeline(device, sprite_premul_pipeline, nullptr);
            if (sprite_premul_additive_pipeline) vkDestroyPipeline(device, sprite_premul_additive_pipeline, nullptr);
            if (mesh_pipeline) vkDestroyPipeline(device, mesh_pipeline, nullptr);
            if (transparent_pipeline) vkDestroyPipeline(device, transparent_pipeline, nullptr);
            if (mesh_additive_pipeline) vkDestroyPipeline(device, mesh_additive_pipeline, nullptr);
            if (lcd_pipeline) vkDestroyPipeline(device, lcd_pipeline, nullptr);
            if (lcd_additive_pipeline) vkDestroyPipeline(device, lcd_additive_pipeline, nullptr);
            if (lcd_premul_pipeline) vkDestroyPipeline(device, lcd_premul_pipeline, nullptr);
            if (lcd_premul_additive_pipeline) vkDestroyPipeline(device, lcd_premul_additive_pipeline, nullptr);
            if (shadow_pipeline) vkDestroyPipeline(device,shadow_pipeline,nullptr);
            if (skybox_pipeline) vkDestroyPipeline(device,skybox_pipeline,nullptr);
            if (mesh_additive_top_pipeline) vkDestroyPipeline(device,mesh_additive_top_pipeline,nullptr);
            if (allocator) for(auto& image:shadow_images) destroy_image(image);
            if (shadow_sampler) vkDestroySampler(device,shadow_sampler,nullptr);
            if (pipeline_layout) vkDestroyPipelineLayout(device, pipeline_layout, nullptr);
            if (pipeline_cache) vkDestroyPipelineCache(device, pipeline_cache, nullptr);
            if (sampler) vkDestroySampler(device, sampler, nullptr);
            if (sprite_sampler) vkDestroySampler(device, sprite_sampler, nullptr);
            if (descriptors) vkDestroyDescriptorPool(device, descriptors, nullptr);
            if (frame_layout) vkDestroyDescriptorSetLayout(device, frame_layout, nullptr);
            if (texture_layout) vkDestroyDescriptorSetLayout(device, texture_layout, nullptr);
            if (shadow_layout) vkDestroyDescriptorSetLayout(device,shadow_layout,nullptr);
            if (upload_pool) vkDestroyCommandPool(device, upload_pool, nullptr);
            if(decoupled.pool)vkDestroyCommandPool(device,decoupled.pool,nullptr);decoupled.pool={};decoupled.commands.clear();decoupled.command_done.clear();if(decoupled.timeline)vkDestroySemaphore(device,decoupled.timeline,nullptr);decoupled.timeline={};
            if (paced.head) vkDestroySemaphore(device, paced.head, nullptr);
            if (timeline) vkDestroySemaphore(device, timeline, nullptr);
            if (allocator) vmaDestroyAllocator(allocator);
            vkDestroyDevice(device, nullptr);
        }
        if (surface) vkDestroySurfaceKHR(instance, surface, nullptr);
        if (debug) vkDestroyDebugUtilsMessengerEXT(instance, debug, nullptr);
        if (instance) vkDestroyInstance(instance, nullptr);
    }
};
template<class Fn> int32_t call(void* context, Fn&& fn) {
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);renderer->note_phase_call();
    // Guest publications can arrive on the game thread while the render thread
    // records/submits. Timeline allocation, pools and queue access share one owner.
    // A pipelined end_frame completes, and deferred calls replay, before any call.
    auto lock_at=std::chrono::steady_clock::now();
    // Census: entry offset into the recorder's idle gap (read racily; census only).
    int64_t gap_entry=renderer->pipeline_census&&renderer->gap_open&&renderer->last_record_end.time_since_epoch().count()?int64_t(std::chrono::duration_cast<std::chrono::microseconds>(lock_at-renderer->last_record_end).count()):-1;
    std::unique_lock lock(renderer->api_mutex);
#if defined(_WIN32)
    if(renderer->pipeline_census){uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-lock_at).count());renderer->lock_wait_us+=us;
        if(us>20){renderer->lock_request_since_launch_us+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(lock_at-renderer->tl_launch).count());++renderer->lock_blocked;void* frames[4]{};CaptureStackBackTrace(0,4,frames,nullptr);for(void* frame:frames){auto& site=renderer->lock_sites[frame];++site[0];site[1]+=us;}}}
#endif
    try { descriptor_batch::FlushOnExit batch_exit;struct Notify{Renderer* r;~Notify(){if(r->gate_waiters)r->record_cv.notify_all();}} notify{renderer};renderer->pass_frame_gate(lock);
        if(renderer->record_pending||renderer->record_running){auto start=std::chrono::steady_clock::now();renderer->await_recording(lock);renderer->tl_waited_call=true;renderer->tl_waited_frame=true;uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-start).count());renderer->pipelined_wait_us+=us;++renderer->pipelined_waits;
        if(renderer->on_frame_owner()){++renderer->owner_waits;renderer->owner_wait_us+=us;}
        if(renderer->pipeline_census){auto& t=renderer->wait_threads[Renderer::thread_label()];++t.first;t.second+=us;}
#if defined(_WIN32)
        if(renderer->pipeline_census){void* frames[3]{};CaptureStackBackTrace(0,3,frames,nullptr);for(void* frame:frames){auto& site=renderer->pipelined_wait_sites[frame];++site.first;site.second+=us;}}
#endif
        } bool waited=renderer->tl_waited_call;renderer->tl_waited_call=false; renderer->await_recording(lock);
        auto woke_at=std::chrono::steady_clock::now();
        // A frame may have opened while this call waited for the recording (the frame owner's begin_frame woke at the
        // same recording end and took api_mutex first): wait it out again before running inside it.
        while(renderer->frame_gate&&renderer->frame_gated()){renderer->pass_frame_gate(lock);renderer->await_recording(lock);} if(waited)renderer->gap_mark("gap waited awake us"); renderer->join_cells_emit(); if(waited)renderer->gap_mark("gap waited cells joined us"); auto replay_at=std::chrono::steady_clock::now();renderer->flush_deferred();
        renderer->join_cells_emit(); if(waited)renderer->gap_mark("gap waited replayed us");
        if(waited&&renderer->pipeline_census&&renderer->last_record_end.time_since_epoch().count()){auto since=[&](auto t){return std::chrono::duration<double,std::micro>(t-renderer->last_record_end).count();};
            renderer->record_count("gap census woke us",since(woke_at));renderer->record_count("gap census replay start us",since(replay_at));renderer->record_count("gap census replay end us",since(std::chrono::steady_clock::now()));}
#if defined(_WIN32)
        if(renderer->pipeline_census){bool presenting=renderer->present_pending&&renderer->present_stage.pending();auto at=std::chrono::steady_clock::now();
            // Census: calls between a recording's end and the next launch (the recorder's idle gap), with start offset.
            bool gap=renderer->gap_open&&renderer->last_record_end.time_since_epoch().count(),waited_frame=renderer->tl_waited_frame;uint64_t gap_start=gap?uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(at-renderer->last_record_end).count()):0;if(gap_start>5000)gap=false;int32_t result=fn(*renderer);
            uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());void* frames[4]{};CaptureStackBackTrace(0,4,frames,nullptr);
            for(void* frame:frames){auto& site=renderer->call_sites[frame];++site[0];site[1]+=us;if(presenting)site[2]+=us;if(gap){for(auto* sites:{&renderer->gap_sites,waited_frame?&renderer->gap_waited_sites:nullptr})if(sites){auto& g=(*sites)[frame];++g[0];g[1]+=gap_start;g[2]+=us;g[3]+=gap_entry>=0&&gap_entry<=int64_t(gap_start)?uint64_t(gap_entry):gap_start;}}}return result;}
#endif
        return fn(*renderer); }
    catch (const gpu_opaque::CapacityError& e) { global_error = e.what(); return gpu_opaque::capacity_result; }
    catch (const std::exception& e) { global_error = e.what(); return -1; }
    catch (...) { global_error = "unknown native Vulkan error"; return -1; }
}
}

template<class Fn> int32_t call_deferrable_scene(void* context, Fn fn);
// Stage A's first scene call that needs a result waits for stage B(N)'s world queue, then runs the calls held
// meanwhile, in order. Later calls of the frame pass at once (the ticket is spent).
inline void stage_gate(Renderer* r){
    uint64_t ticket=Renderer::tl_stage_ticket;if(!ticket)return;Renderer::tl_stage_ticket=0;++r->stage_gate_passes;
    if(r->stage_gate_closed(ticket)){
        auto at=std::chrono::steady_clock::now();std::unique_lock lock(r->api_mutex);
        r->wait_record(lock,[&]{return !r->stage_gate_closed(ticket);});
        ++r->stage_gate_waits;r->stage_gate_us+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());}
    std::vector<Renderer::DeferredCall> held;held.swap(Renderer::tl_stage_held);
    for(auto& item:held)if(call_deferrable_scene(r,std::move(item.fn)))throw std::runtime_error(global_error.empty()?"held scene call failed":global_error);
}
// Void calls whose arguments are copied: queued in issue order while a
// pipelined end_frame records, otherwise executed as ordinary calls.
template<class Fn> int32_t call_deferrable(void* context, Fn original) {
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);
    auto fn=renderer->capture_reflex(std::move(original));
    if(renderer->report_submit_error())return -1;
    if(Renderer::tl_capturing){renderer->note_phase_call();std::lock_guard queue(renderer->deferred_mutex);renderer->captured.push_back({std::move(fn),false});++renderer->captured_calls;return 0;}
    if(!renderer->wait_open_frame())return -1;
    {std::lock_guard queue(renderer->deferred_mutex);if(renderer->record_in_flight){renderer->note_phase_call();renderer->deferred.push_back({std::move(fn),false});return 0;}}
    return call(context,fn);
}
// Scene calls: proceed once an early-released recording has taken its snapshots (applying only scene-only
// deferred calls meanwhile); otherwise, and without early release, they behave like call().
template<class Fn> int32_t call_scene(void* context, Fn&& fn) {
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);
    try{stage_gate(renderer);}catch(const std::exception& e){global_error=e.what();return -1;}
    renderer->check_scene_caller("call_scene");renderer->note_phase_call();
    if(!renderer->early_release)return call(context,std::forward<Fn>(fn));
    while(renderer->relock_wanted.load(std::memory_order_acquire))sevk_jobs::cpu_relax();
    auto lock_at=std::chrono::steady_clock::now();
    std::unique_lock lock(renderer->api_mutex);
    try{
        descriptor_batch::FlushOnExit batch_exit;struct Notify{Renderer* r;~Notify(){if(r->gate_waiters)r->record_cv.notify_all();}} notify{renderer};
        if(renderer->pipeline_census){uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-lock_at).count());if(us>20){++renderer->scene_lock_waits;renderer->scene_lock_us+=us;}}
        renderer->pass_frame_gate(lock);
        auto ready=[&]{return !renderer->record_pending&&(!renderer->record_running||renderer->record_released.load(std::memory_order_acquire));};
        if(renderer->pipeline_census&&!ready()){auto at=std::chrono::steady_clock::now();renderer->wait_record(lock,ready);
            uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());++renderer->scene_waits;renderer->scene_wait_us+=us;
#if defined(_WIN32)
            void* frames[4]{};CaptureStackBackTrace(0,4,frames,nullptr);for(void* frame:frames){auto& site=renderer->scene_wait_sites[frame];++site.first;site.second+=us;}
#endif
        }
        renderer->wait_record(lock,ready);
        // As in call(): a frame that opened while this call waited is waited out before the call runs.
        while(renderer->frame_gate&&renderer->frame_gated()){renderer->pass_frame_gate(lock);renderer->wait_record(lock,ready);}
        WorldState::tl_scene_side=true;renderer->scene_lock=&lock;struct Clear{Renderer* r;~Clear(){r->scene_lock=nullptr;WorldState::tl_scene_side=false;}} clear{renderer};
        renderer->join_cells_emit();
        if(renderer->record_running)renderer->flush_deferred_scene();else{renderer->await_recording(lock);renderer->flush_deferred();}
        return fn(*renderer);
    }
    catch (const gpu_opaque::CapacityError& e) { global_error = e.what(); return gpu_opaque::capacity_result; }
    catch (const std::exception& e) { global_error = e.what(); return -1; }
    catch (...) { global_error = "unknown native Vulkan error"; return -1; }
}
// Deferrable scene-only calls (pass and cell commits): queued while recording, applied by the next scene call.
template<class Fn> int32_t call_deferrable_scene(void* context, Fn original) {
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);
    auto fn=renderer->capture_reflex(std::move(original));
    if(renderer->report_submit_error())return -1;
    // Stage A before its gate opens: held in order, run when the gate opens (stage_gate).
    if(Renderer::tl_stage_ticket&&renderer->build_stages){
        if(renderer->stage_gate_closed(Renderer::tl_stage_ticket)){renderer->note_phase_call();++renderer->stage_held_calls;Renderer::tl_stage_held.push_back({std::move(fn),true});return 0;}
        try{stage_gate(renderer);}catch(const std::exception& e){global_error=e.what();return -1;}}
    renderer->check_scene_caller("call_deferrable_scene");if(!renderer->wait_open_frame())return -1;
    // Once an early-released recording has taken its snapshots, run the call as a scene call (call_scene replays the
    // queued scene calls first, so order holds) instead of copying, queuing and replaying it. Under the frame split
    // Build runs almost entirely while the previous frame records, so every commit took the queue before.
    // SE_VULKAN_DIRECT_SCENE_COMMITS=0 keeps the queue.
    static const bool direct=[]{const char* v=std::getenv("SE_VULKAN_DIRECT_SCENE_COMMITS");return !(v&&std::string(v)=="0");}();
    {std::lock_guard queue(renderer->deferred_mutex);if(renderer->record_in_flight){
        if(!(direct&&renderer->early_release&&renderer->record_released.load(std::memory_order_acquire))){renderer->note_phase_call();renderer->deferred.push_back({std::move(fn),true});return 0;}}}
    if(direct&&renderer->early_release)return call_scene(context,std::move(fn));
    return call(context,fn);
}
// Ordinary calls that change pass or cell state queue_world reads: stage-gated like scene calls.
template<class Fn> int32_t call_gated(void* context, Fn&& fn) {
    if(context){try{stage_gate(static_cast<Renderer*>(context));}catch(const std::exception& e){global_error=e.what();return -1;}}
    return call(context,std::forward<Fn>(fn));
}
// Calls whose state has its own lock: no api_mutex, no wait for recording.
template<class Fn> int32_t call_unlocked(void* context, Fn&& fn) {
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);renderer->note_phase_call();
    try { descriptor_batch::FlushOnExit batch_exit;return fn(*renderer); }
    catch (const std::exception& e) { global_error = e.what(); return -1; }
    catch (...) { global_error = "unknown native Vulkan error"; return -1; }
}
// Reads answered from the launch snapshot while recording; a snapshot
// function returning nullopt falls back to the ordinary (waiting) call.
template<class Snapshot,class Fn> int32_t call_snapshot(void* context,Snapshot&& snapshot,Fn&& fn){
    if (!context) { global_error = "null Vulkan context"; return -1; }
    auto* renderer = static_cast<Renderer*>(context);
    // Two build stages: stage A starts before the previous frame launches, so its feedback reads (occlusion, shadow
    // feedback, flares, resolution, probes) come from the latest launch snapshot, as they did on one build thread
    // while a recording was in flight, instead of waiting out stage B's open frame and collecting.
    // Snapshot functions may queue deferred calls (resolution under an upscaler), so both paths hold deferred_mutex
    // (taken before snapshot_mutex, as everywhere): without it a push raced flush_deferred's swap and replayed an
    // empty std::function ("bad function call" in EndUploads).
    if(renderer->build_stages&&renderer->snapshot_published.load(std::memory_order_acquire)){std::lock_guard queue(renderer->deferred_mutex);std::lock_guard read(renderer->snapshot_mutex);std::optional<int32_t> result=snapshot(*renderer);if(result)return *result;}
    if(!renderer->wait_open_frame())return -1;
    {std::lock_guard queue(renderer->deferred_mutex);if(renderer->record_in_flight){std::lock_guard read(renderer->snapshot_mutex);std::optional<int32_t> result=snapshot(*renderer);if(result)return *result;}}
    return call(context,fn);
}
template<class T> struct Copied {std::vector<T> values;bool null=true;const T* get()const{return null?nullptr:values.data();}};
template<class T> Copied<T> copy_in(const T* data,uint64_t count){Copied<T> copy;copy.null=!data;if(data&&count)copy.values.assign(data,data+count);return copy;}
inline Copied<uint8_t> copy_bytes(const void* data,uint64_t bytes){return copy_in(static_cast<const uint8_t*>(data),bytes);}

uint32_t SEVK_CALL sevk_api_version() { return SEVK_ABI_VERSION; }
int32_t SEVK_CALL sevk_probe(SevkProbe* probe) {
    if (!probe || probe->size != sizeof(SevkProbe)) { global_error = "probe ABI size mismatch"; return -1; }
    VkInstance instance{};
    try {
        std::memset(probe, 0, sizeof(*probe)); probe->size = sizeof(*probe); probe->abi_version = SEVK_ABI_VERSION;
        load_loader(); check(vkEnumerateInstanceVersion(&probe->loader_api), "query loader API");
        probe->validation_available = layer_available("VK_LAYER_KHRONOS_validation");
        instance = create_instance({}, false, nullptr, nullptr);
        check(vkEnumeratePhysicalDevices(instance, &probe->device_count, nullptr), "enumerate probe GPUs");
        std::vector<VkPhysicalDevice> devices(probe->device_count); uint32_t count = probe->device_count;
        check(vkEnumeratePhysicalDevices(instance, &count, devices.data()), "enumerate probe GPUs");
        for (auto device : devices) {
            VkPhysicalDeviceProperties properties{}; vkGetPhysicalDeviceProperties(device, &properties); uint32_t flags{};
            bool supported = properties.apiVersion >= minimum_api && features_supported(device, flags);
            if (supported) ++probe->compatible_device_count;
            if (!probe->device_api || (supported && probe->compatible_device_count == 1)) { probe->device_api = properties.apiVersion; probe->features = flags; copy_text(probe->device_name, properties.deviceName); }
        }
        vkDestroyInstance(instance, nullptr); instance = {};
        copy_text(probe->detail, probe->compatible_device_count ? "Vulkan 1.4 required features available; surface compatibility checked during create" : "No compatible Vulkan 1.4 device");
        return probe->compatible_device_count ? 0 : -2;
    } catch (const std::exception& e) { if (instance) vkDestroyInstance(instance, nullptr); global_error = e.what(); copy_text(probe->detail, global_error); return -1; }
}
void* active_context;
int32_t SEVK_CALL sevk_create(const SevkCreateInfo* info, void** context) {
    if (!context) { global_error = "null output context"; return -1; } *context = nullptr;
    if (!info || info->size != sizeof(SevkCreateInfo) || info->abi_version != SEVK_ABI_VERSION) { global_error = "create ABI version/size mismatch"; return -1; }
    descriptor_batch::install();auto* renderer = new Renderer();
    try { renderer->init(*info); *context = renderer; active_context = renderer; return 0; }
    catch (const std::exception& e) { global_error = e.what(); delete renderer; return -1; }
    catch (...) { global_error = "unknown error creating Vulkan context"; delete renderer; return -1; }
}
int32_t SEVK_CALL sevk_set_texture_anisotropy(void* context, uint32_t samples) { return call(context, [&](Renderer& r) { r.set_anisotropy(samples); return 0; }); }
int32_t SEVK_CALL sevk_set_model_texture_quality(void* context, uint32_t mip_skip) { return call(context,[&](Renderer& r){r.set_model_texture_quality(mip_skip);return 0;}); }
int32_t SEVK_CALL sevk_resize(void* context, uint32_t width, uint32_t height, uint32_t vsync) { return call(context, [&](Renderer& r) { r.resize(width,height,vsync != 0); return 0; }); }
int32_t SEVK_CALL sevk_resize_output(void* context,uint32_t width,uint32_t height,uint32_t logical_width,uint32_t logical_height,uint32_t vsync) { return call(context,[&](Renderer& r) { r.resize_output(width,height,logical_width,logical_height,vsync!=0);return 0; }); }
int32_t SEVK_CALL sevk_set_exclusive_fullscreen(void* context, uint32_t enabled, void* monitor) { return call(context, [&](Renderer& r) {
    r.exclusive_requested = enabled != 0 && monitor != nullptr; r.exclusive_monitor = r.exclusive_requested ? monitor : nullptr; r.exclusive_denied = false;
    r.exclusive_fallback = r.exclusive_lost = r.exclusive_released = false; r.exclusive_extent_moves = 0; return 0; }); }
int32_t SEVK_CALL sevk_get_exclusive_fullscreen(void* context, uint32_t* acquired) { return call(context, [&](Renderer& r) { if (!acquired) throw std::runtime_error("exclusive fullscreen output is required"); *acquired = r.exclusive_held ? 1u : 0u; return 0; }); }
int32_t SEVK_CALL sevk_get_gpu_opaque_capabilities(void* context,SevkGpuOpaqueCapabilities* caps){
    return call(context,[&](Renderer& r){if(!caps||caps->size!=sizeof(*caps)||caps->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("GPU opaque caps ABI mismatch");*caps=r.opaque_caps;return 0;});
}
int32_t SEVK_CALL sevk_opaque_reference_init(void* context,const SevkOpaqueReferenceConfig* config){return call(context,[&](Renderer& r){if(!config)throw std::runtime_error("null opaque reference configuration");r.init_opaque_reference(*config);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_actor(void* context,uint32_t index,const SevkOpaqueActor* actor){return call(context,[&](Renderer& r){if(!actor)throw std::runtime_error("null opaque reference actor");r.update_opaque_reference_actor(index,*actor);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_actors(void* context,const uint32_t* indices,const SevkOpaqueActor* actors,uint32_t count,const void* objects,uint32_t bytes){return call(context,[&](Renderer& r){r.update_opaque_reference_actors(indices,actors,count,objects,bytes);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_appearances(void* context,const SevkOpaqueAppearanceUpdate* updates,uint32_t count,const SevkOpaqueAppearance* entries,uint32_t total){return call(context,[&](Renderer& r){r.update_opaque_reference_appearances(updates,count,entries,total);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_frame(void* context,const SevkOpaqueFrame* frame,const SevkOpaqueView* views,uint32_t count){return call(context,[&](Renderer& r){if(!frame)throw std::runtime_error("null opaque reference frame");r.queue_opaque_reference_frame(*frame,views,count);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_depth(void* context,uint32_t view,float* pixels,uint32_t count,double* camera,float* projection){return call(context,[&](Renderer& r){r.readback_opaque_reference_depth(view,pixels,count,camera,projection);return 0;});}
int32_t SEVK_CALL sevk_opaque_stock_pipeline(void* context,uint32_t id,uint32_t old,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(context,[&](Renderer& r){r.init_opaque_stock_pipeline(id,old,vs,vb,ps,pb);return 0;});}
#include "gpu_opaque_resident_exports.inc"
int32_t SEVK_CALL sevk_opaque_stock_inputs(void* context,uint64_t mesh,const void* objects,uint32_t bytes,uint32_t old,uint32_t main,uint32_t depth){return call(context,[&](Renderer& r){r.set_opaque_stock_inputs(mesh,objects,bytes,old,main,depth);return 0;});}
int32_t SEVK_CALL sevk_opaque_stock_batches(void* context,const SevkOpaqueStockBatch* batches,uint32_t count,const uint64_t* meshes,uint32_t parts,const void* objects,uint32_t bytes){return call(context,[&](Renderer& r){r.set_opaque_stock_batches(batches,count,meshes,parts,objects,bytes);return 0;});}
int32_t SEVK_CALL sevk_opaque_reference_readback(void* context,SevkOpaqueSelector* selectors,uint32_t actor_count,SevkOpaqueSelection* selections,uint32_t selection_count,SevkOpaqueReference* refs,uint32_t ref_capacity,SevkOpaqueIndirect* args,SevkOpaqueDrawRecord* draws,uint32_t draw_capacity,uint32_t* counts,uint32_t view_count,uint32_t* errors){
    return call(context,[&](Renderer& r){r.readback_opaque_reference(selectors,actor_count,selections,selection_count,refs,ref_capacity,args,draws,draw_capacity,counts,view_count,errors);return 0;});
}
int32_t SEVK_CALL sevk_opaque_predicate_readback(void* context,uint32_t* predicates,uint32_t count,uint32_t* errors){
    return call(context,[&](Renderer& r){r.readback_opaque_predicates(predicates,count,errors);return 0;});
}
int32_t SEVK_CALL sevk_upload_texture(void* context, uint64_t id, uint32_t width, uint32_t height, uint32_t format, uint32_t srgb, const void* data, uint64_t bytes) {
    return call(context, [&](Renderer& r) { r.upload_texture(id,width,height,format,srgb != 0,data,bytes); return 0; });
}
int32_t SEVK_CALL sevk_upload_mesh(void* context, uint64_t id, const SevkVertex* vertices, uint32_t vertex_count, const uint32_t* indices, uint32_t index_count) {
    return call(context, [&](Renderer& r) { r.upload_mesh(id,vertices,vertex_count,indices,index_count); return 0; });
}
int32_t SEVK_CALL sevk_update_stream_texture(void* context,uint64_t id,uint32_t width,uint32_t height,uint32_t format,const void* data,uint64_t bytes) {
    // While recording, keep only the latest frame per texture and queue one upload for it, applied before the
    // next frame opens; video frames otherwise waited for the whole recording.
    if(context&&id&&data&&bytes==uint64_t(width)*height*4&&width&&height&&width<=16384&&height<=16384&&format<=1){auto* r=static_cast<Renderer*>(context);bool in_flight;{std::lock_guard q(r->deferred_mutex);in_flight=r->record_in_flight;}
        if(in_flight){bool enqueue;{std::lock_guard s(r->stream_mutex);auto& pending=r->pending_streams[id];pending.width=width;pending.height=height;pending.format=format;pending.output=sevk_reflex::output_for(r);
                auto* bytes_in=static_cast<const uint8_t*>(data);pending.data.assign(bytes_in,bytes_in+bytes);enqueue=!pending.queued;pending.queued=true;}
            if(enqueue){std::lock_guard q(r->deferred_mutex);r->deferred.push_back({[id](Renderer& renderer){renderer.apply_pending_stream(id);return 0;},false});}
            return 0;}}
    return call(context,[&](Renderer& r){r.update_stream_texture(id,width,height,format,data,bytes);return 0;});
}
int32_t SEVK_CALL sevk_upload_texture_mips(void* context, uint64_t id, uint32_t width, uint32_t height, uint32_t format, uint32_t srgb, const void* data, uint64_t bytes, uint32_t mip_count) {
    return call(context, [&](Renderer& r) { r.upload_texture(id,width,height,format,srgb!=0,data,bytes,false,mip_count); return 0; });
}
int32_t SEVK_CALL sevk_set_lights(void* context, const SevkLight* lights, uint32_t count) {
    return call_deferrable(context,[lights_copy=copy_in(lights,count),count](Renderer& r){auto* lights=lights_copy.get(); if (r.recording || count>r.point_light_limit+64 || (!lights && count)) throw std::runtime_error("invalid local light batch");
        if(count>64 && (!r.world.lights[0]||!r.world.lights[1]||!r.world.lights[2]))throw std::runtime_error("large local light batches require stock world lighting");
        uint32_t points=0;for(uint32_t i=0;i<count;++i){if(lights[i].flags&1){if(i>=64)throw std::runtime_error("spotlight identity exceeds the 64-slot shadow mask");}else if(++points>r.point_light_limit)throw std::runtime_error("point-light limit exceeded");}
        if (count) std::memcpy(r.lights.data(),lights,count*sizeof(SevkLight)); r.light_count=count; return 0; });
}
int32_t SEVK_CALL sevk_set_shadow_cascades(void* context,const float* matrices,uint32_t count,const float* splits) {
    return call_deferrable(context,[matrices_copy=copy_in(matrices,uint64_t(count)*16),splits_copy=copy_in(splits,count),count](Renderer& r){auto* matrices=matrices_copy.get();auto* splits=splits_copy.get();if(r.recording || count>8 || (count && (!matrices || !splits))) throw std::runtime_error("invalid shadow cascade batch");
        for(uint32_t i=0;i<count;++i) if(!std::isfinite(splits[i]) || splits[i]<=0 || (i && splits[i]<=splits[i-1])) throw std::runtime_error("shadow splits must be positive and increasing");
        for(uint32_t i=0;i<count*16;++i)if(!std::isfinite(matrices[i]))throw std::runtime_error("nonfinite shadow matrix");
        if(count) {std::memcpy(r.shadow_matrices,matrices,count*16*sizeof(float));std::memcpy(r.shadow_splits,splits,count*sizeof(float));}else r.shadow_pass_constants_provided=false;r.shadow_count=count;return 0;});
}
int32_t SEVK_CALL sevk_set_shadow_pass_constants(void* ctx,const void* data,uint32_t bytes){return call_deferrable(ctx,[data_copy=copy_bytes(data,bytes),bytes](Renderer& r){const void* data=data_copy.get();if(r.recording || (bytes!=0 && bytes!=1200) || (!data&&bytes))throw std::runtime_error("invalid stock shadow constant buffer");if(bytes){uint32_t count;std::memcpy(&count,static_cast<const uint8_t*>(data)+1192,4);if(count!=r.shadow_count)throw std::runtime_error("shadow constant count mismatch");std::memcpy(r.shadow_pass_constants.data(),data,bytes);}r.shadow_pass_constants_provided=bytes!=0;return 0;});}
int32_t SEVK_CALL sevk_set_shadow_schedule(void* context,uint32_t enabled,uint32_t update_mask,uint32_t valid_mask){
    return call_deferrable(context,[enabled,update_mask,valid_mask](Renderer& r){uint32_t active=(1u<<r.shadow_count)-1;if(r.recording || enabled>3 || ((update_mask|valid_mask)&~active))throw std::runtime_error("invalid shadow scheduling mask");r.scheduled_shadows=(enabled&1)!=0;r.shadow_usage.enabled=(enabled&2)!=0;r.shadow_update_mask=update_mask;r.shadow_valid_mask=valid_mask;return 0;});
}
// Offscreen (LCD) renders are deferrable: while a recording is in flight they replay in issue order at the
// next waiting call instead of blocking message processing on the recording.
int32_t SEVK_CALL sevk_render_texture(void* context, uint64_t id, uint32_t width, uint32_t height, const float* clear, const SevkSprite* sprites, uint32_t count) {
    return call_deferrable(context,[id,width,height,clear_copy=copy_in(clear,4),sprites_copy=copy_in(sprites,count),count](Renderer& r) { r.render_texture(id,width,height,clear_copy.get(),sprites_copy.get(),count,float(width),float(height)); return 0; });
}
int32_t SEVK_CALL sevk_render_texture_aspect(void* context, uint64_t id, uint32_t width, uint32_t height, const float* clear, const SevkSprite* sprites, uint32_t count, float logical_width, float logical_height) {
    return call_deferrable(context,[id,width,height,clear_copy=copy_in(clear,4),sprites_copy=copy_in(sprites,count),count,logical_width,logical_height](Renderer& r) { r.render_texture(id,width,height,clear_copy.get(),sprites_copy.get(),count,logical_width,logical_height); return 0; });
}
int32_t SEVK_CALL sevk_begin_frame(void* context, const SevkFrameInfo* frame) { return call(context, [&](Renderer& r) { if (!frame) throw std::runtime_error("null frame"); return r.begin_frame(*frame); }); }
int32_t SEVK_CALL sevk_render_texture_mips(void* context,uint64_t id,uint32_t width,uint32_t height,const float* clear,const SevkSprite* sprites,uint32_t count,float logical_width,float logical_height,uint32_t generate_mips){return call_deferrable(context,[id,width,height,clear_copy=copy_in(clear,4),sprites_copy=copy_in(sprites,count),count,logical_width,logical_height,generate_mips](Renderer& r){if(generate_mips>1)throw std::runtime_error("invalid LCD mip option");r.render_texture(id,width,height,clear_copy.get(),sprites_copy.get(),count,logical_width,logical_height,generate_mips!=0);return 0;});}
int32_t SEVK_CALL sevk_draw_mesh(void* context, const SevkDrawMesh* draw) { return call(context, [&](Renderer& r) { if (!draw) throw std::runtime_error("null draw"); r.draw_mesh(*draw); return 0; }); }
int32_t SEVK_CALL sevk_draw_lines(void* context, const SevkLineVertex* vertices, uint32_t count, uint32_t flags) { return call(context, [&](Renderer& r) { r.draw_lines(vertices, count, flags); return 0; }); }
int32_t SEVK_CALL sevk_draw_sprites(void* context, const SevkSprite* sprites, uint32_t count) { return call(context, [&](Renderer& r) { if ((!sprites && count) || count > 1000000) throw std::runtime_error("invalid sprite batch"); r.draw_sprites(sprites,count); return 0; }); }
int32_t SEVK_CALL sevk_end_frame(void* context) { return call(context, [&](Renderer& r) { return r.end_frame(); }); }
// Records frame N on a worker while managed frame N+1 runs; see call_deferrable.
// A scene mutation without outputs that a capturing thread queues instead of running (Plan 3 milestone 3).
template<class Fn> bool capture_scene(void* context,Fn fn){
    if(!context||!Renderer::tl_capturing)return false;auto* renderer=static_cast<Renderer*>(context);
    std::lock_guard queue(renderer->deferred_mutex);renderer->captured.push_back({renderer->capture_reflex(std::move(fn)),true});++renderer->captured_calls;return true;}
int32_t SEVK_CALL sevk_set_build_capture(void* ctx,uint32_t enable){
    Renderer::tl_capturing=enable!=0;
    // Two stages: a capturing stage A takes the next ticket (one per captured frame, matched by sevk_stage_queued).
    if(enable&&ctx){auto* r=static_cast<Renderer*>(ctx);if(r->build_stages){std::lock_guard lock(r->api_mutex);Renderer::tl_stage_ticket=++r->stage_a_frames;Renderer::tl_stage_held.clear();}}
    return 0;}
// Stage B, after QueueWorld (or a stage A that failed and replayed its own capture): the captured frame's world is
// queued, so the next stage A's scene calls may run.
int32_t SEVK_CALL sevk_stage_queued(void* ctx){
    if(!ctx){global_error="null Vulkan context";return -1;}auto* r=static_cast<Renderer*>(ctx);
    {std::lock_guard lock(r->api_mutex);r->stage_b_queued.fetch_add(1,std::memory_order_acq_rel);}r->record_cv.notify_all();return 0;}
// Plan 3 milestone 5: queue-time pass snapshots and lazy upload batching for two build stages.
int32_t SEVK_CALL sevk_set_build_stages(void* ctx,uint32_t enable){return call(ctx,[&](Renderer& r){r.build_stages=enable!=0;if(!r.build_stages)for(auto& v:r.queued_views){v.valid=false;v.groups.clear();v.streams.clear();}return 0;});}
// Ends a frame's capture (stage A): its calls move to the sealed queue, in frame order, for stage B to replay.
int32_t SEVK_CALL sevk_seal_build_capture(void* ctx){
    if(!ctx){global_error="null Vulkan context";return -1;}auto* renderer=static_cast<Renderer*>(ctx);
    // A stage A without scene calls still spends its ticket here (and applies a held-back pass clear).
    try{stage_gate(renderer);}catch(const std::exception& e){global_error=e.what();return -1;}
    std::lock_guard queue(renderer->deferred_mutex);renderer->sealed.push_back({});renderer->sealed.back().swap(renderer->captured);return 0;}
// Replays the oldest sealed frame's calls in issue order, each through its own path (deferred while a recording is in
// flight). Calls captured but not yet sealed (the next frame's stage A) stay put.
int32_t SEVK_CALL sevk_replay_build_capture(void* ctx){
    if(!ctx){global_error="null Vulkan context";return -1;}auto* renderer=static_cast<Renderer*>(ctx);if(Renderer::tl_capturing){global_error="build capture replayed while capturing";return -1;}
    std::vector<Renderer::DeferredCall> work;{std::lock_guard queue(renderer->deferred_mutex);if(renderer->sealed.empty())return 0;work.swap(renderer->sealed.front());renderer->sealed.pop_front();++renderer->captured_replays;}
    for(auto& item:work){int32_t result=item.scene?call_deferrable_scene(ctx,std::move(item.fn)):call_deferrable(ctx,std::move(item.fn));if(result)return result;}
    return 0;}
// Census phase of the calling thread (Plan 3 milestone 3); no lock, no wait.
int32_t SEVK_CALL sevk_set_census_phase(void*,uint32_t phase){Renderer::tl_census_phase=phase;return 0;}
int32_t SEVK_CALL sevk_end_frame_async(void* context) { return call(context, [&](Renderer& r) { return r.end_frame_async(); }); }
// Not call(): it must neither wait for a recording nor replay deferred calls, and must keep the thread's last error.
int32_t SEVK_CALL sevk_abandon_frame(void* context) {
    if(!context){global_error="null Vulkan context";return -1;}auto* r=static_cast<Renderer*>(context);
    {std::lock_guard lock(r->api_mutex);
        // Another thread's open frame is not this caller's to drop. One handed to the recording worker is closed there.
        if(r->recording&&(r->frame_owner!=std::this_thread::get_id()||r->record_pending||r->record_running))return 1;
        r->drop_failed_frame("its launch was abandoned");}
    r->record_cv.notify_all();return 0;}
int32_t SEVK_CALL sevk_remove_resource(void* context, uint32_t kind, uint64_t id) { return call(context, [&](Renderer& r) { r.remove(kind,id); return 0; }); }
int32_t SEVK_CALL sevk_get_stats(void* context, SevkStats* stats) {
    auto copy=[&](Renderer& r) {
    if (!stats || stats->size != sizeof(SevkStats)) throw std::runtime_error("stats ABI size mismatch");
    r.stats.meshes=r.meshes.size()+r.world.meshes.size()+r.stock.meshes.size();r.stats.textures=r.textures.size()+r.world.cubes.size()+r.world.arrays.size(); *stats = r.stats;
    // The recorder's ordinal advances at enqueue time for motion and guest history.
    // The ABI reports only frames whose queue submission actually succeeded.
    stats->submitted_frames=r.accepted_direct_frames+r.accepted_async_frames.load();
    stats->device_lost=r.device_lost.load()?1:0;
    if(r.submit_error.load()==VK_ERROR_DEVICE_LOST){
        // Detailed device diagnostics read recording state. Query them here, after
        // joining recording, rather than from the FIFO or a split-scene caller.
        if(r.fifo_device_fault.empty())r.fifo_device_fault="asynchronous frame-queue submit failed (VkResult -4, device lost)"+r.gpu_fault_report();
        copy_text(stats->detail,r.fifo_device_fault);
    }else copy_text(stats->detail,!r.last_validation_error.empty()?r.last_validation_error:(r.error.empty()?r.recent_validation:r.error));return 0;};
    auto* r=static_cast<Renderer*>(context);
    if(r&&r->submit_error.load()){
        // Terminal diagnostics remain readable without replaying abandoned calls.
        std::unique_lock lock(r->api_mutex);r->record_cv.wait(lock,[&]{return !r->record_pending&&!r->record_running;});
        try{return copy(*r);}catch(const std::exception& e){global_error=e.what();return -1;}
    }
    return call(context,[&](Renderer& renderer){renderer.collect();return copy(renderer);});
}
int32_t SEVK_CALL sevk_readback(void* context, void* rgba8, uint64_t bytes) { return call(context, [&](Renderer& r) { r.readback(rgba8,bytes); return 0; }); }
int32_t SEVK_CALL sevk_request_readback(void* context) {return call(context,[&](Renderer& r) {if(!r.readback_supported) throw std::runtime_error("capture unsupported by presentation surface");r.picture.kind=0;r.capture_requested=true;return 0;});}
int32_t SEVK_CALL sevk_request_picture(void* context,uint32_t kind) {return call(context,[&](Renderer& r) {if(kind!=SEVK_PICTURE_WORLD&&kind!=SEVK_PICTURE_ENLARGED) throw std::runtime_error("unknown picture kind");
    if(kind==SEVK_PICTURE_WORLD&&!r.readback_supported) throw std::runtime_error("capture unsupported by presentation surface");r.picture={};r.picture.kind=kind;r.capture_requested=true;return 0;});}
int32_t SEVK_CALL sevk_get_picture(void* context,uint32_t* width,uint32_t* height,uint32_t* pixel_bytes) {if(!width||!height||!pixel_bytes)return -1;return call(context,[&](Renderer& r) {
    const bool ready=r.capture_valid&&r.picture.kind;*width=ready?r.picture.width:0;*height=ready?r.picture.height:0;*pixel_bytes=ready?r.picture.pixel_bytes:0;return 0;});}
int32_t SEVK_CALL sevk_read_picture(void* context,void* pixels,uint64_t bytes) {return call(context,[&](Renderer& r) {r.picture_read(pixels,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_picture_scale(void* context,float scale,float* applied) {if(!applied||!std::isfinite(scale))return -1;return call(context,[&](Renderer& r) {
    if(r.recording) throw std::runtime_error("picture scale cannot change during recording");
    const bool was=Renderer::picture_enlarging();*applied=r.picture_fit(scale);const bool now=*applied>0;
    Renderer::picture_scale().store(*applied,std::memory_order_release);
    if(now&&!was)r.ngx_picture_begin();
    if(was&&!now){r.render_fraction=1;r.ngx_picture_end();}return 0;});}
void SEVK_CALL sevk_destroy(void* context) { if (active_context == context) active_context = nullptr; if(context){auto* r=static_cast<Renderer*>(context);r->record_stage.wait();
    // SE_VULKAN_PIPELINE_REPORT=<file>: pipelined frames, cascade-mask prediction misses and waits,
    // plus native pass packing joins that blocked, split into render thread and recording worker.
    if(!r->gpu_pass.path.empty())if(FILE* f=std::fopen(r->gpu_pass.path.c_str(),"w")){const auto& g=r->gpu_pass;double frames=double(std::max<uint64_t>(1,g.frames));
        {double sf=double(std::max<uint64_t>(1,g.stat_frames));std::fprintf(f,"{\"MainGeometryStats\":{\"Frames\":%llu,\"VertexInvocations\":%.0f,\"ClippingPrimitives\":%.0f,\"FragmentInvocations\":%.0f},",(unsigned long long)g.stat_frames,g.stat_sums[0]/sf,g.stat_sums[1]/sf,g.stat_sums[2]/sf);}
        // SE_VULKAN_GPU_OPAQUE_TIMING=1: the resident compute's stages in dispatch order (stage id, mean us per sampled frame).
        if(const auto& t=r->opaque_compute_times;t[0]){static constexpr uint32_t order[10]{0,9,8,7,1,4,5,6,2,3};const auto& z=r->opaque_compute_sizes;std::fprintf(f,"\"OpaqueCompute\":{\"Frames\":%llu,\"Actors\":%llu,\"Parts\":%llu,\"Views\":%llu,\"StageUs\":{",(unsigned long long)t[0],(unsigned long long)z[0],(unsigned long long)z[1],(unsigned long long)z[2]);
            for(uint32_t i=0;i<10;++i)std::fprintf(f,"%s\"%u\":%.2f",i?",":"",order[i],double(t[i+1])/1000.0/double(t[0]));std::fprintf(f,"}},");}
        if(barrier_census::enabled){std::lock_guard guard(barrier_census::lock);double bf=double(std::max<uint64_t>(1,barrier_census::frames));std::fprintf(f,"\"Barriers\":[");
            for(size_t i=0;i<barrier_census::rows.size();++i){const auto& b=barrier_census::rows[i];std::fprintf(f,"%s{\"Mark\":\"%s\",\"Calls\":%.2f,\"Full\":%.2f}",i?",":"",b.name.c_str(),double(b.calls)/bf,double(b.full)/bf);}std::fprintf(f,"],");}
        std::fprintf(f,"\"Frames\":%llu,\"FrameMs\":%.4f,\"Scope\":\"Primary command buffer; interval from each frame mark to the next, per sampled frame. Overlapping work is attributed to the earlier mark.\",\"Passes\":[",(unsigned long long)g.frames,g.frame_ms/frames);
        for(size_t i=0;i<g.passes.size();++i)std::fprintf(f,"%s{\"Name\":\"%s\",\"Ms\":%.4f,\"Frames\":%llu}",i?",":"",g.passes[i].first.c_str(),g.passes[i].second.first/frames,(unsigned long long)g.passes[i].second.second);
        std::fprintf(f,"]}\n");std::fclose(f);}
    if(r->record_laps.enabled)if(FILE* f=std::fopen(r->record_laps.path.c_str(),"w")){const auto& l=r->record_laps;double frames=double(std::max<uint64_t>(1,l.frames));
        std::fprintf(f,"{\"Frames\":%llu,\"Scope\":\"Recording-thread CPU wall time from each frame mark or lap to the next, per recorded frame.\",\"Laps\":[",(unsigned long long)l.frames);
        for(size_t i=0;i<l.laps.size();++i)std::fprintf(f,"%s{\"Name\":\"%s\",\"Ms\":%.4f,\"Calls\":%llu,\"MCycles\":%.4f}",i?",":"",l.laps[i].first.c_str(),l.laps[i].second.first/frames/1000.0,(unsigned long long)l.laps[i].second.second,i<l.lap_cycles.size()?l.lap_cycles[i].second/frames/1e6:0.0);
        std::fprintf(f,"],\"Counters\":[");
        for(size_t i=0;i<l.counters.size();++i)std::fprintf(f,"%s{\"Name\":\"%s\",\"PerFrame\":%.4f,\"Samples\":%llu}",i?",":"",l.counters[i].first.c_str(),l.counters[i].second.first/frames,(unsigned long long)l.counters[i].second.second);
        std::fprintf(f,"]}\n");std::fclose(f);}
    if(const char* path=std::getenv("SE_VULKAN_PIPELINE_REPORT"))if(FILE* f=std::fopen(path,"w")){std::fprintf(f,"{\"PipelinedFrames\":%llu,\"MaskMismatches\":%llu,\"Waits\":%llu,\"WaitUs\":%llu,\"PackingBlocked\":%llu,\"PackingBlockedUs\":%llu,\"PackingWorkerBlocked\":%llu,\"PackingWorkerBlockedUs\":%llu,\"DeferredFlushes\":%llu,\"DeferredCalls\":%llu,\"DeferredUs\":%llu,\"BeginLapUs\":[%llu,%llu,%llu,%llu,%llu,%llu,%llu,%llu],\"TimelineFrames\":%llu,\"TimelineUs\":[%llu,%llu,%llu,%llu,%llu],\"FenceNotReady\":%llu,\"WaitFlushes\":%llu,\"WaitFlushUs\":%llu,\"WaitSemaphoreUs\":%llu",(unsigned long long)r->pipelined_frames,(unsigned long long)r->pipelined_mask_mismatches,(unsigned long long)r->pipelined_waits,(unsigned long long)r->pipelined_wait_us,(unsigned long long)r->packing_blocked[0],(unsigned long long)r->packing_blocked_us[0],(unsigned long long)r->packing_blocked[1],(unsigned long long)r->packing_blocked_us[1],(unsigned long long)r->deferred_flushes,(unsigned long long)r->deferred_calls,(unsigned long long)r->deferred_us,(unsigned long long)r->begin_lap_us[0],(unsigned long long)r->begin_lap_us[1],(unsigned long long)r->begin_lap_us[2],(unsigned long long)r->begin_lap_us[3],(unsigned long long)r->begin_lap_us[4],(unsigned long long)r->begin_lap_us[5],(unsigned long long)r->begin_lap_us[6],(unsigned long long)r->begin_lap_us[7],(unsigned long long)r->tl_frames,(unsigned long long)r->tl_us[0],(unsigned long long)r->tl_us[1],(unsigned long long)r->tl_us[2],(unsigned long long)r->tl_us[3],(unsigned long long)r->tl_us[4],(unsigned long long)r->tl_waited,(unsigned long long)r->wait_flushes,(unsigned long long)r->wait_flush_us,(unsigned long long)r->wait_sem_us);
#if defined(_WIN32)
        // Each wait records its innermost frames; only frames resolving to an export are listed.
        HANDLE process=GetCurrentProcess();bool symbols=SymInitialize(process,nullptr,TRUE);
        auto sites=[&](const char* label,const std::map<void*,std::pair<uint64_t,uint64_t>>& addresses){std::map<std::string,std::pair<uint64_t,uint64_t>> exports;
            if(symbols){alignas(SYMBOL_INFO) char buffer[sizeof(SYMBOL_INFO)+256]{};auto* info=reinterpret_cast<SYMBOL_INFO*>(buffer);
                for(auto& [address,site]:addresses){info->SizeOfStruct=sizeof(SYMBOL_INFO);info->MaxNameLen=255;DWORD64 offset=0;
                    if(SymFromAddr(process,DWORD64(address),&offset,info)&&std::strncmp(info->Name,"sevk_",5)==0){auto& e=exports[info->Name];e.first+=site.first;e.second+=site.second;}}}
            std::fprintf(f,",\"%s\":[",label);bool first=true;for(auto& [name,site]:exports){std::fprintf(f,"%s{\"Export\":\"%s\",\"Waits\":%llu,\"WaitUs\":%llu}",first?"":",",name.c_str(),(unsigned long long)site.first,(unsigned long long)site.second);first=false;}std::fprintf(f,"]");};
        sites("Sites",r->pipelined_wait_sites);sites("PackingSites",r->packing_wait_sites);sites("GateSites",r->gate_sites);sites("OffOwnerSceneSites",r->offowner_scene_sites);sites("SceneWaitSites",r->scene_wait_sites);
        {std::map<std::string,std::array<uint64_t,3>> exports;
            if(symbols){alignas(SYMBOL_INFO) char buffer[sizeof(SYMBOL_INFO)+256]{};auto* info=reinterpret_cast<SYMBOL_INFO*>(buffer);
                for(auto& [address,site]:r->call_sites){info->SizeOfStruct=sizeof(SYMBOL_INFO);info->MaxNameLen=255;DWORD64 offset=0;
                    if(SymFromAddr(process,DWORD64(address),&offset,info)&&std::strncmp(info->Name,"sevk_",5)==0){auto& e=exports[info->Name];for(int i=0;i<3;i++)e[i]+=site[i];}}}
            {std::map<std::string,std::array<uint64_t,2>> locks;if(symbols){alignas(SYMBOL_INFO) char lb[sizeof(SYMBOL_INFO)+256]{};auto* li=reinterpret_cast<SYMBOL_INFO*>(lb);
                for(auto& [address,site]:r->lock_sites){li->SizeOfStruct=sizeof(SYMBOL_INFO);li->MaxNameLen=255;DWORD64 offset=0;if(SymFromAddr(process,DWORD64(address),&offset,li)&&std::strncmp(li->Name,"sevk_",5)==0){auto& e=locks[li->Name];e[0]+=site[0];e[1]+=site[1];}}}
                std::fprintf(f,",\"LockWaitUs\":%llu,\"RecordEndSinceLaunchUs\":%llu,\"RecordEnds\":%llu,\"LockRequestSinceLaunchUs\":%llu,\"LockBlocked\":%llu,\"PostSubmitUs\":[%llu,%llu,%llu,%llu,%llu],\"SortReuses\":%llu,\"ParallelMainFrames\":%llu,\"LockSites\":[",(unsigned long long)r->lock_wait_us,(unsigned long long)r->tl_record_end_us,(unsigned long long)r->tl_record_ends,(unsigned long long)r->lock_request_since_launch_us,(unsigned long long)r->lock_blocked,(unsigned long long)r->tl_post_us[0],(unsigned long long)r->tl_post_us[1],(unsigned long long)r->tl_post_us[2],(unsigned long long)r->tl_post_us[3],(unsigned long long)r->tl_post_us[4],(unsigned long long)r->world.sort_reuses,(unsigned long long)r->world.parallel_main_frames);bool lf=true;for(auto& [name,site]:locks){std::fprintf(f,"%s{\"Export\":\"%s\",\"Waits\":%llu,\"Us\":%llu}",lf?"":",",name.c_str(),(unsigned long long)site[0],(unsigned long long)site[1]);lf=false;}std::fprintf(f,"]");}
            {std::map<std::pair<std::string,uint32_t>,uint64_t> phases;if(symbols){alignas(SYMBOL_INFO) char pb[sizeof(SYMBOL_INFO)+256]{};auto* pi=reinterpret_cast<SYMBOL_INFO*>(pb);
                std::lock_guard lock(r->phase_sites_mutex);for(auto& [key,count]:r->phase_sites){pi->SizeOfStruct=sizeof(SYMBOL_INFO);pi->MaxNameLen=255;DWORD64 offset=0;if(SymFromAddr(process,DWORD64(key.first),&offset,pi)&&std::strncmp(pi->Name,"sevk_",5)==0)phases[{pi->Name,key.second}]+=count;}}
                std::fprintf(f,",\"PhaseCallSites\":[");bool pf=true;for(auto& [key,count]:phases){std::fprintf(f,"%s{\"Export\":\"%s\",\"Phase\":%u,\"Calls\":%llu}",pf?"":",",key.first.c_str(),key.second,(unsigned long long)count);pf=false;}std::fprintf(f,"]");}
            // GapWaitedSites: the same, only on frames whose launch thread waited for the recording (stage B ready).
            for(auto [key,source]:{std::pair<const char*,decltype(&r->gap_sites)>{"GapSites",&r->gap_sites},{"GapWaitedSites",&r->gap_waited_sites}}){std::map<std::string,std::array<uint64_t,4>> gaps;if(symbols){alignas(SYMBOL_INFO) char gb[sizeof(SYMBOL_INFO)+256]{};auto* gi=reinterpret_cast<SYMBOL_INFO*>(gb);
                for(auto& [address,site]:*source){gi->SizeOfStruct=sizeof(SYMBOL_INFO);gi->MaxNameLen=255;DWORD64 offset=0;if(SymFromAddr(process,DWORD64(address),&offset,gi)&&std::strncmp(gi->Name,"sevk_",5)==0){auto& e=gaps[gi->Name];for(int i=0;i<4;i++)e[i]+=site[i];}}}
                std::fprintf(f,",\"%s\":[",key);bool gf=true;for(auto& [name,site]:gaps){std::fprintf(f,"%s{\"Export\":\"%s\",\"Calls\":%llu,\"EntryUs\":%llu,\"StartUs\":%llu,\"Us\":%llu}",gf?"":",",name.c_str(),(unsigned long long)site[0],(unsigned long long)site[3],(unsigned long long)site[1],(unsigned long long)site[2]);gf=false;}std::fprintf(f,"]");}
            std::fprintf(f,",\"CallSites\":[");bool first=true;for(auto& [name,site]:exports){std::fprintf(f,"%s{\"Export\":\"%s\",\"Calls\":%llu,\"Us\":%llu,\"PresentUs\":%llu}",first?"":",",name.c_str(),(unsigned long long)site[0],(unsigned long long)site[1],(unsigned long long)site[2]);first=false;}std::fprintf(f,"]");}
        if(symbols)SymCleanup(process);
#endif
        std::fprintf(f,",\"FrameGate\":%d,\"GateOffOwnerCalls\":%llu,\"GateWaits\":%llu,\"GateWaitUs\":%llu,\"OffOwnerSceneCalls\":%llu,\"OffOwnerScenePending\":%llu",int(r->frame_gate),(unsigned long long)r->gate_offowner_calls,(unsigned long long)r->gate_waits,(unsigned long long)r->gate_wait_us,(unsigned long long)r->offowner_scene_calls.load(),(unsigned long long)r->offowner_scene_pending.load());
        std::fprintf(f,",\"LatchWaits\":%llu,\"LatchWaitUs\":%llu,\"RootRecomposed\":%llu,\"RootBindings\":%llu",(unsigned long long)r->latch_waits,(unsigned long long)r->latch_wait_us,(unsigned long long)r->gpu_resident.registry.root_recomposed(),(unsigned long long)r->gpu_resident.registry.root_bindings());
        std::fprintf(f,",\"SceneWaits\":%llu,\"SceneWaitUs\":%llu,\"SceneLockWaits\":%llu,\"SceneLockUs\":%llu,\"OwnerWaits\":%llu,\"OwnerWaitUs\":%llu",(unsigned long long)r->scene_waits,(unsigned long long)r->scene_wait_us,(unsigned long long)r->scene_lock_waits,(unsigned long long)r->scene_lock_us,(unsigned long long)r->owner_waits,(unsigned long long)r->owner_wait_us);
        std::fprintf(f,",\"CapturedCalls\":%llu,\"CaptureReplays\":%llu",(unsigned long long)r->captured_calls,(unsigned long long)r->captured_replays);
        std::fprintf(f,",\"StageGatePasses\":%llu,\"StageGateWaits\":%llu,\"StageGateUs\":%llu,\"StageHeldCalls\":%llu",(unsigned long long)r->stage_gate_passes,(unsigned long long)r->stage_gate_waits,(unsigned long long)r->stage_gate_us,(unsigned long long)r->stage_held_calls);
        std::fprintf(f,",\"UploadFlushes\":%llu,\"UploadPresentJoinUs\":%llu,\"UploadSubmitUs\":%llu",(unsigned long long)r->upload_flushes,(unsigned long long)r->upload_present_us,(unsigned long long)r->upload_submit_us);
        std::fprintf(f,",\"WaitThreads\":[");{bool wf=true;for(auto& [name,site]:r->wait_threads){std::string clean;for(char c:name)if(c!='"'&&c!='\\')clean.push_back(c);std::fprintf(f,"%s{\"Thread\":\"%s\",\"Waits\":%llu,\"WaitUs\":%llu}",wf?"":",",clean.c_str(),(unsigned long long)site.first,(unsigned long long)site.second);wf=false;}}std::fprintf(f,"]");
        std::fprintf(f,",\"LaunchLapUs\":[%llu,%llu,%llu,%llu,%llu]",(unsigned long long)r->launch_lap_us[0],(unsigned long long)r->launch_lap_us[1],(unsigned long long)r->launch_lap_us[2],(unsigned long long)r->launch_lap_us[3],(unsigned long long)r->launch_lap_us[4]);
        std::fprintf(f,",\"EndUploadCalls\":%llu,\"EndUploadUs\":%llu,\"EndUploadSlow\":%llu,\"EndUploadInFlight\":%llu,\"EndUploadInFlightUs\":%llu",(unsigned long long)r->end_upload_calls,(unsigned long long)r->end_upload_us,(unsigned long long)r->end_upload_slow,(unsigned long long)r->end_upload_in_flight,(unsigned long long)r->end_upload_in_flight_us);
        std::fprintf(f,"}\n");std::fclose(f);}} delete static_cast<Renderer*>(context); }
// The calling thread's last failure (milestone 5): a shared per-renderer string could be rewritten by another
// thread while this one copies it. Every wrapper records its failure in the thread-local global_error.
const char* SEVK_CALL sevk_last_error(void*) { return global_error.c_str(); }
int32_t SEVK_CALL sevk_init_gbuffer(void* ctx,const void* vs,uint64_t vb,const void* ps,uint64_t pb) {return call(ctx,[&](Renderer& r){r.init_stock(vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_upload_gbuffer_mesh(void* ctx,uint64_t id,const SevkGBufferVertex* v,uint32_t vc,const uint32_t* i,uint32_t ic) {return call(ctx,[&](Renderer& r){r.upload_stock(id,v,vc,i,ic);return 0;});}
int32_t SEVK_CALL sevk_render_gbuffer(void* ctx,uint32_t w,uint32_t h,const void* frame,uint32_t fb,const float* proj,const SevkGBufferDraw* draws,uint32_t count) {return call(ctx,[&](Renderer& r){r.render_stock(w,h,frame,fb,proj,draws,count);return 0;});}
int32_t SEVK_CALL sevk_readback_gbuffer(void* ctx,uint32_t attachment,void* pixels,uint64_t bytes) {return call(ctx,[&](Renderer& r){r.read_stock(attachment,pixels,bytes);return 0;});}
int32_t SEVK_CALL sevk_get_gbuffer_stats(void* ctx,SevkGBufferStats* stats) {return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(SevkGBufferStats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("stock stats ABI mismatch");*stats=r.stock.stats;stats->size=sizeof(*stats);stats->abi_version=SEVK_ABI_VERSION;return 0;});}
int32_t SEVK_CALL sevk_begin_uploads(void* ctx){return call_deferrable(ctx,[](Renderer& r){r.begin_uploads();return 0;});}
// Census: the export's whole cost from entry to exit (lock, gate, recording wait, deferred replay, flush), to set
// against the managed EndUploads phase.
int32_t SEVK_CALL sevk_end_uploads(void* ctx){
    auto* renderer=static_cast<Renderer*>(ctx);
    if(!renderer||!renderer->pipeline_census)return call(ctx,[&](Renderer& r){r.end_uploads();return 0;});
    bool in_flight;{std::lock_guard q(renderer->deferred_mutex);in_flight=renderer->record_in_flight;}
    auto at=std::chrono::steady_clock::now();int32_t result=call(ctx,[&](Renderer& r){r.end_uploads();return 0;});
    uint64_t us=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());
    std::lock_guard sites(renderer->offowner_sites_mutex);++renderer->end_upload_calls;renderer->end_upload_us+=us;if(us>100)++renderer->end_upload_slow;
    if(in_flight){++renderer->end_upload_in_flight;renderer->end_upload_in_flight_us+=us;}
    return result;}
int32_t SEVK_CALL sevk_get_work_stats(void* ctx,SevkWorkStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{*stats=r.snapshot.work;return 0;},[&](Renderer& r){*stats=r.work;return 0;});}
int32_t SEVK_CALL sevk_get_performance_stats(void* ctx,SevkPerformanceStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("performance stats ABI mismatch");*stats=r.performance;return 0;});}
int32_t SEVK_CALL sevk_set_texture_validation_cache(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("queue policy cannot change during recording");r.world.texture_validation_cache=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_set_async_policy(void* ctx,uint32_t packing,uint32_t cells){return call(ctx,[&](Renderer& r){if(r.recording||packing>1||cells>1)throw std::runtime_error("invalid async policy");r.pass_scene.scene.set_async_packing(packing!=0);r.settle_cells();r.deferred_cell_emission=cells!=0;return 0;});}
int32_t SEVK_CALL sevk_get_plan2_counters(void* ctx,uint64_t* counters,uint32_t count){if(!counters||count<4)return -1;return call(ctx,[&](Renderer& r){counters[0]=r.arena_hits;counters[1]=r.arena_misses;counters[2]=r.cells_async_hits;counters[3]=r.cells_async_misses;return 0;});}
int32_t SEVK_CALL sevk_set_parallel_recipes(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){r.settle_cells();r.parallel_recipes=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_set_parallel_world_queue(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("queue policy cannot change during recording");r.world.parallel_queue=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_register_world_recipe(void* ctx,const SevkWorldRecipe* recipe,uint64_t* handle){return call(ctx,[&](Renderer& r){if(!recipe || !handle)throw std::runtime_error("missing recipe/handle");*handle=r.register_world_recipe(*recipe);return 0;});}
int32_t SEVK_CALL sevk_register_world_recipes(void* ctx,const SevkWorldRecipe* recipes,uint32_t count,uint64_t* handles){return call(ctx,[&](Renderer& r){if(count&&(!recipes||!handles))throw std::runtime_error("missing recipes/handles");if(count>65536)throw std::runtime_error("recipe batch too large");r.register_world_recipes(recipes,count,handles);return 0;});}
int32_t SEVK_CALL sevk_world_object_arena(void* ctx,uint32_t bytes,uint8_t** objects){if(!objects)return -1;*objects=nullptr;return call_scene(ctx,[&](Renderer& r){*objects=r.world_object_arena(bytes);return 0;});}
int32_t SEVK_CALL sevk_queue_world_recipes(void* ctx,const void* frame,uint32_t fb,const float* projection,const float* inverse,const SevkRecipeDraw* draws,uint32_t count,const uint8_t* objects,uint32_t object_bytes,const uint8_t* instances,uint32_t instance_bytes){return call_scene(ctx,[&](Renderer& r){r.queue_world_recipes(frame,fb,projection,inverse,draws,count,objects,object_bytes,instances,instance_bytes);return 0;});}
int32_t SEVK_CALL sevk_register_model(void* ctx,const SevkModelPart* parts,uint32_t count,const uint8_t* objects,uint32_t bytes,uint64_t* handle){return call(ctx,[&](Renderer& r){if(!handle)throw std::runtime_error("model handle output missing");*handle=r.register_model(parts,count,objects,bytes);return 0;});}
int32_t SEVK_CALL sevk_register_model_ordered(void* ctx,const SevkModelPart* parts,const SevkOldPartOrder* orders,uint32_t count,const uint8_t* objects,uint32_t bytes,uint64_t* handle){return call(ctx,[&](Renderer& r){if(!handle||!orders)throw std::runtime_error("ordered model input missing");*handle=r.register_model(parts,count,objects,bytes,orders);return 0;});}
int32_t SEVK_CALL sevk_clear_models(void* ctx){return call_gated(ctx,[&](Renderer& r){r.clear_models();return 0;});}
int32_t SEVK_CALL sevk_append_models(void* ctx,const SevkModelInstance* instances,uint32_t count,const uint32_t* order,uint32_t legacy_count,uint32_t* remap){return call(ctx,[&](Renderer& r){r.append_models(instances,count,order,legacy_count,remap);return 0;});}
int32_t SEVK_CALL sevk_world_main_order(void* ctx,const SevkMainDrawOrder* orders,uint32_t count){return call_scene(ctx,[&](Renderer& r){r.set_world_main_order(orders,count);return 0;});}
int32_t SEVK_CALL sevk_world_old_order(void* ctx,const SevkOldPartOrder* orders,uint32_t count){return call_scene(ctx,[&](Renderer& r){r.set_world_old_order(orders,count);return 0;});}
int32_t SEVK_CALL sevk_world_draw_owners(void* ctx,const uint32_t* owners,uint32_t count){return call_scene(ctx,[&](Renderer& r){r.set_world_draw_owners(owners,count);return 0;});}
int32_t SEVK_CALL sevk_world_resident_main_owners(void* ctx,const SevkMainOwnerOrder* set,uint32_t set_count,const uint32_t* removed,uint32_t removed_count){if((!set&&set_count)||(!removed&&removed_count)||set_count>1000000||removed_count>1000000)return -1;
    return call_deferrable(ctx,[set_copy=copy_in(set,set_count),set_count,removed_copy=copy_in(removed,removed_count),removed_count](Renderer& r){auto& map=r.world.resident_main_owners;
        auto& revision=r.world.resident_main_order_revision;
        for(uint32_t i=0;i<set_count;++i)if(!set_copy.get()[i].group)throw std::runtime_error("invalid resident main owner order");
        for(uint32_t i=0;i<removed_count;++i)if(map.erase(removed_copy.get()[i]))++revision;
        for(uint32_t i=0;i<set_count;++i){
            auto o=set_copy.get()[i];auto [it,inserted]=map.try_emplace(o.owner,o.group);
            if(inserted)++revision;
            else if(it->second!=o.group){it->second=o.group;++revision;}
        }
        return 0;});}
int32_t SEVK_CALL sevk_world_main_owners(void* ctx,const SevkMainOwnerOrder* owners,uint32_t count){return call_scene(ctx,[&](Renderer& r){r.set_world_main_owners(owners,count);return 0;});}
int32_t SEVK_CALL sevk_get_model_group_stats(void* ctx,SevkModelGroupStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("model group stats ABI mismatch");*stats=r.world.models.stats;return 0;});}
int32_t SEVK_CALL sevk_get_recipe_stats(void* ctx,SevkRecipeStats* stats){return call(ctx,[&](Renderer& r){r.settle_cells();if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("recipe stats ABI mismatch");*stats=r.world.current().recipe_stats;return 0;});}
int32_t SEVK_CALL sevk_get_queue_work_stats(void* ctx,SevkQueueWorkStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("queue work stats ABI mismatch");*stats=r.world.current().queue_work;return 0;});}
int32_t SEVK_CALL sevk_set_world_indirect(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("indirect policy cannot change during recording");r.world.indirect_requested=enabled!=0;r.saved_shadows=false;return 0;});}
int32_t SEVK_CALL sevk_set_hdr_quality(void* ctx,uint32_t high_quality){return call(ctx,[&](Renderer& r){r.set_hdr_quality(high_quality);return 0;});}
int32_t SEVK_CALL sevk_set_geometry_arena(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("geometry policy cannot change during recording");r.world.geometry_arena_requested=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_get_geometry_arena_stats(void* ctx,SevkGeometryArenaStats* stats){return call(ctx,[&](Renderer& r){
    if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("geometry arena stats ABI mismatch");
    *stats=SevkGeometryArenaStats{sizeof(*stats),SEVK_ABI_VERSION,r.world.geometry_arena_requested?1u:0u};
    auto read=[](const std::vector<GeometryPage>& pages,uint32_t& count,uint64_t& live,uint64_t& capacity){for(const auto& p:pages)if(p.block){++count;VmaStatistics s{};vmaGetVirtualBlockStatistics(p.block,&s);live+=s.allocationBytes*p.unit;capacity+=p.buffer.bytes;}};
    read(r.world.vertex_pages,stats->vertex_pages,stats->vertex_live,stats->vertex_capacity);read(r.world.index_pages,stats->index_pages,stats->index_live,stats->index_capacity);return 0;});}
int32_t SEVK_CALL sevk_get_indirect_stats(void* ctx,SevkIndirectStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("indirect stats ABI mismatch");*stats=r.world.indirect_stats;stats->supported=r.world.indirect_supported;stats->enabled=r.world.indirect_supported&&r.world.indirect_requested;return 0;});}
int32_t SEVK_CALL sevk_get_queue_validation_stats(void* ctx,SevkQueueValidationStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("queue validation stats ABI mismatch");*stats=r.world.current().validation_stats;return 0;});}
int32_t SEVK_CALL sevk_get_presentation_stats(void* ctx,SevkPresentationStats* stats){return call(ctx,[&](Renderer& r){
    if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("presentation stats ABI mismatch");
    *stats=SevkPresentationStats{sizeof(*stats),SEVK_ABI_VERSION,r.swapchain?1u:0u,r.stats.surface_ready,r.vsync?1u:0u,
        r.swapchain?uint32_t(r.actual_present_mode):UINT32_MAX,uint32_t(r.swap_images.size()),r.swapchain_generation};return 0;});}
int32_t SEVK_CALL sevk_set_async_present(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("presentation policy cannot change during recording");r.join_present();r.async_present=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_get_present_samples(void* ctx,uint64_t after,SevkPresentSample* samples,uint32_t capacity,uint32_t* count,uint64_t* oldest){return call(ctx,[&](Renderer& r){if(!count||!oldest||(!samples&&capacity)||capacity>4096)throw std::runtime_error("invalid present sample buffer");r.poll_present();*count=0;*oldest=r.present_samples.empty()?0:r.present_samples.front().sequence;for(const auto& sample:r.present_samples)if(sample.sequence>after){if(*count==capacity)break;samples[(*count)++]=sample;}return 0;});}
int32_t SEVK_CALL sevk_get_present_flow_stats(void* ctx,SevkPresentFlowStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("present flow ABI mismatch");r.poll_present();*stats=r.present_flow;stats->enabled=r.async_present?1u:0u;stats->pending=r.present_pending?1u:0u;return 0;});}
int32_t SEVK_CALL sevk_init_world_pipeline(void* ctx,uint32_t id,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_world_pipeline(id,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_set_world_voxel_indexed(void* ctx,uint32_t id,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_world_voxel_indexed(id,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_init_object_motion(void* ctx,uint32_t kind,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_object_motion(kind,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_init_indexed_attachment(void* ctx,uint32_t slot,uint32_t format,uint32_t kind,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_indexed_attachment(slot,format,kind,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_init_indexed_motion(void* ctx,uint32_t kind,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_indexed_motion(kind,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_declare_gbuffer_attachment(void* ctx,uint32_t slot,uint32_t format){return call(ctx,[&](Renderer& r){r.declare_gbuffer_attachment(slot,format);return 0;});}
int32_t SEVK_CALL sevk_init_gbuffer_attachment(void* ctx,uint32_t slot,uint32_t format,uint32_t kind,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_gbuffer_attachment(slot,format,kind,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_init_world_lighting(void* ctx,uint32_t kind,const void* spv,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_world_lighting(kind,spv,bytes);return 0;});}
int32_t SEVK_CALL sevk_upload_world_mesh(void* ctx,uint64_t id,const SevkWorldVertex* v,uint32_t vc,const uint32_t* i,uint32_t ic){return call(ctx,[&](Renderer& r){r.upload_world_mesh(id,v,vc,i,ic);return 0;});}
int32_t SEVK_CALL sevk_register_world_mesh_range(void* ctx,uint64_t id,uint64_t source,uint32_t first,uint32_t count){return call(ctx,[&](Renderer& r){r.register_world_mesh_range(id,source,first,count);return 0;});}
int32_t SEVK_CALL sevk_upload_voxel_mesh(void* ctx,uint64_t id,const void* vertices,uint32_t vc,const uint32_t* indices,uint32_t ic){return call(ctx,[&](Renderer& r){r.upload_world_mesh(id,vertices,vc,indices,ic,24);return 0;});}
int32_t SEVK_CALL sevk_apply_voxel_meshes_deferred(void* ctx,const SevkVoxelMeshUpload* uploads,uint32_t count,const uint64_t* removes,uint32_t remove_count,uint64_t sequence){
    if((count&&!uploads)||(remove_count&&!removes)||!sequence){global_error="invalid deferred voxel mesh batch";return -1;}
    return call_deferrable(ctx,[uploads_copy=copy_in(uploads,count),count,removes_copy=copy_in(removes,remove_count),remove_count,sequence](Renderer& r){
        r.apply_voxel_meshes(uploads_copy.get(),count,removes_copy.get(),remove_count);r.voxels.mesh_applied->store(sequence,std::memory_order_release);return 0;});}
int32_t SEVK_CALL sevk_voxel_meshes_applied(void* ctx,uint32_t wait,uint64_t* sequence){
    if(!sequence||wait>1){global_error="invalid voxel mesh sequence query";return -1;}
    if(wait)return call(ctx,[&](Renderer& r){*sequence=r.voxels.mesh_applied->load(std::memory_order_acquire);return 0;});
    return call_unlocked(ctx,[&](Renderer& r){*sequence=r.voxels.mesh_applied->load(std::memory_order_acquire);return 0;});}
int32_t SEVK_CALL sevk_apply_voxel_meshes(void* ctx,const SevkVoxelMeshUpload* uploads,uint32_t count,const uint64_t* removes,uint32_t remove_count){return call(ctx,[&](Renderer& r){r.apply_voxel_meshes(uploads,count,removes,remove_count);return 0;});}
int32_t SEVK_CALL sevk_upload_voxel_array(void* ctx,uint64_t id,uint32_t w,uint32_t h,uint32_t fmt,uint32_t srgb,uint32_t layers,uint32_t mips,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.upload_voxel_array(id,w,h,fmt,srgb!=0,layers,mips,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_voxel_material(void* ctx,uint64_t id,const void* constants,uint32_t bytes,const uint64_t* arrays,uint64_t random){return call(ctx,[&](Renderer& r){r.set_voxel_material(id,constants,bytes,arrays,random);return 0;});}
int32_t SEVK_CALL sevk_queue_world(void* ctx,const void* frame,uint32_t fb,const float* projection,const float* inverse,const SevkWorldDraw* draws,uint32_t count){
    // Only the empty submission defers; populated legacy draws carry blob offsets. It is a scene call: the
    // clear must stay ordered with the QueueWorld that follows it while an early-released recording runs.
    // A capturing stage A queues the clear for stage B, which queues the world after it.
    if(!frame&&!count){if(capture_scene(ctx,[fb,projection,inverse](Renderer& r){r.queue_world(nullptr,fb,projection,inverse,nullptr,0);return 0;}))return 0;
        return call_deferrable_scene(ctx,[fb,projection,inverse](Renderer& r){r.queue_world(nullptr,fb,projection,inverse,nullptr,0);return 0;});}
    return call(ctx,[&](Renderer& r){r.queue_world(frame,fb,projection,inverse,draws,count);return 0;});
}
int32_t SEVK_CALL sevk_queue_world_retained(void* ctx,const void* frame,uint32_t fb,const float* projection,const float* inverse,const SevkWorldDraw* draws,uint32_t count,const uint64_t* ids){return call(ctx,[&](Renderer& r){if(count && !ids)throw std::runtime_error("retained object identities missing");r.queue_world(frame,fb,projection,inverse,draws,count,ids);return 0;});}
int32_t SEVK_CALL sevk_world_object_alignment(void* ctx,uint32_t* alignment){return call(ctx,[&](Renderer& r){if(!alignment || !r.world.alignment)throw std::runtime_error("world alignment unavailable");*alignment=uint32_t(r.world.alignment);return 0;});}
int32_t SEVK_CALL sevk_queue_world_blob(void* ctx,const void* frame,uint32_t fb,const float* projection,const float* inverse,const SevkWorldDraw* draws,uint32_t count,const uint8_t* objects,uint32_t object_bytes,const uint8_t* instances,uint32_t instance_bytes){return call(ctx,[&](Renderer& r){if(!count || !objects || !object_bytes)throw std::runtime_error("empty world blob");r.queue_world(frame,fb,projection,inverse,draws,count,nullptr,objects,object_bytes,instances,instance_bytes);return 0;});}
int32_t SEVK_CALL sevk_get_object_record_stats(void* ctx,SevkObjectRecordStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("object record stats ABI mismatch");const auto& o=r.world.object_records;*stats={sizeof(*stats),SEVK_ABI_VERSION,r.world.retained_objects?1u:0u,uint32_t(o.records.size()),r.world.retained_objects?uint32_t(o.selected.size()):0u,r.world.retained_objects?o.changed:0u,o.live,o.data.size(),r.world.object_uploaded_bytes};return 0;});}

int32_t SEVK_CALL sevk_upload_world_cube(void* ctx,uint64_t id,uint32_t w,uint32_t h,uint32_t fmt,uint32_t srgb,const void* bytes,uint64_t size){return call(ctx,[&](Renderer& r){r.upload_world_cube(id,w,h,fmt,srgb!=0,bytes,size);return 0;});}
int32_t SEVK_CALL sevk_upload_world_cube_mips(void* ctx,uint64_t id,uint32_t w,uint32_t h,uint32_t fmt,uint32_t srgb,const void* bytes,uint64_t size,uint32_t mips){return call(ctx,[&](Renderer& r){if(srgb>1)throw std::runtime_error("invalid cube color space");r.upload_world_cube(id,w,h,fmt,srgb!=0,bytes,size,mips);return 0;});}
int32_t SEVK_CALL sevk_set_world_skybox(void* ctx,uint64_t id){return call(ctx,[&](Renderer& r){if(id && !r.world.cubes.count(id))throw std::runtime_error("missing world cube");r.world.skybox=id;r.world.probe_skybox=0;return 0;});}
int32_t SEVK_CALL sevk_set_world_skyboxes(void* ctx,uint64_t visible,uint64_t indirect){return call_deferrable(ctx,[visible,indirect](Renderer& r){if((visible && !r.world.cubes.count(visible)) || (indirect && !r.world.cubes.count(indirect)))throw std::runtime_error("missing visible/indirect world cube");r.world.skybox=visible;r.world.probe_skybox=indirect;return 0;});}

int32_t SEVK_CALL sevk_get_voxel_stats(void* ctx,SevkVoxelStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){stats->frames=r.world.voxel_frames;stats->draws=r.world.voxel_draws;stats->meshes=0;for(auto& p:r.world.meshes)if(p.second.vertex_stride==24)++stats->meshes;stats->arrays=r.world.arrays.size();stats->materials=r.world.voxel_materials.size();return 0;});}

int32_t SEVK_CALL sevk_build_voxel_array(void* ctx,uint64_t id,uint32_t size,uint32_t srgb,const uint64_t* sources,uint32_t layers){return call(ctx,[&](Renderer& r){r.build_voxel_array(id,size,srgb!=0,sources,layers);return 0;});}

int32_t SEVK_CALL sevk_init_environment(void* ctx,uint32_t stage,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_environment(stage,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_shadow_options(void* ctx,uint32_t flags){return call_deferrable(ctx,[flags](Renderer& r){if(r.recording || flags>1)throw std::runtime_error("invalid shadow options");r.shadow_blur_enabled=flags!=0;return 0;});}
int32_t SEVK_CALL sevk_prepare_postprocess_generation(void* ctx,uint64_t expected,const SevkPostprocessModule* modules,uint32_t count,uint64_t* generation){return call(ctx,[&](Renderer& r){if(!generation)throw std::runtime_error("null postprocess generation output");*generation=r.post_prepare_generation(expected,modules,count);return 0;});}
int32_t SEVK_CALL sevk_set_gbuffer_velocity_probe(void* ctx,uint32_t mode){return call(ctx,[&](Renderer& r){r.set_gbuffer_velocity_probe(mode);return 0;});}
int32_t SEVK_CALL sevk_native_owner_capabilities(void* ctx,SevkNativeOwnerCapabilities* state){if(!ctx||!state||state->size!=sizeof(*state)||state->abi_version!=SEVK_ABI_VERSION)return -1;*state={sizeof(*state),SEVK_ABI_VERSION,7u|(static_cast<Renderer*>(ctx)->gbuffer_velocity_supported?8u:0u)|16u|32u|64u|(static_cast<Renderer*>(ctx)->world.voxel_resident_requested?128u:0u),8192,117};return 0;}
int32_t SEVK_CALL sevk_prepare_native_generation(void* ctx,const SevkNativeGeneration* input,uint64_t* generation){if(!input||!generation||input->size!=sizeof(*input)||input->abi_version!=SEVK_ABI_VERSION||input->flags&~1u)return -1;auto request=*input;return call(ctx,[&](Renderer& r){*generation=r.post_prepare_generation(request.expected_revision,request.modules,request.count,request.flags);return 0;});}
int32_t SEVK_CALL sevk_activate_postprocess_generation(void* ctx,uint64_t generation){return call(ctx,[&](Renderer& r){r.post_queue_generation(generation);r.post_activate_pending();return 0;});}
int32_t SEVK_CALL sevk_discard_postprocess_generation(void* ctx,uint64_t generation){return call(ctx,[&](Renderer& r){r.post_discard_generation(generation);return 0;});}
int32_t SEVK_CALL sevk_get_postprocess_generation(void* ctx,uint32_t stage,SevkPostprocessGenerationStats* result){return call(ctx,[&](Renderer& r){r.post_generation_status(stage,result);return 0;});}
int32_t SEVK_CALL sevk_init_postprocess(void* ctx,uint32_t stage,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_postprocess(stage,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_hbao(void* ctx,const SevkHbaoConfig* config){if(!config)return -1;return call_deferrable(ctx,[config_copy=*config](Renderer& r){auto* config=&config_copy;r.set_hbao(*config);return 0;});}
int32_t SEVK_CALL sevk_set_hbao_jitter(void* ctx,const float* values,uint32_t count){return call(ctx,[&](Renderer& r){r.set_hbao_jitter(values,count);return 0;});}
int32_t SEVK_CALL sevk_init_probes(void* ctx,uint32_t stage,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_probes(stage,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_probes(void* ctx,const SevkProbeConfig* config){if(!config)return -1;return call(ctx,[&](Renderer& r){r.set_probes(*config);return 0;});}
int32_t SEVK_CALL sevk_set_probes_prefilter(void* ctx,const SevkProbeConfig* config,uint32_t skip_levels){if(!config)return -1;return call(ctx,[&](Renderer& r){r.set_probes(*config,skip_levels);return 0;});}
int32_t SEVK_CALL sevk_get_probe_stats(void* ctx,SevkProbeStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){*stats=r.probes.stats;stats->ready=r.probes.ready;stats->next_face=r.probes.face;return 0;});}
// Readiness and next face only: exact during an early-released recording (the probe plan fixes both), so the
// per-frame face mask does not wait for recording. The counters in sevk_get_probe_stats are not.
int32_t SEVK_CALL sevk_get_probe_state(void* ctx,uint32_t* ready,uint32_t* next_face){if(!ready||!next_face)return -1;return call_scene(ctx,[&](Renderer& r){if(r.overlap_from_caller()){*ready=r.probe_post.ready;*next_face=r.probe_post.next_face;return 0;}*ready=r.probes.ready;*next_face=r.probes.face;return 0;});}
int32_t SEVK_CALL sevk_get_probe_schedule_stats(void* ctx,SevkProbeScheduleStats* stats){return call_scene(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("probe schedule stats ABI mismatch");if(r.overlap_from_caller()){stats->stage=r.probe_post_stage;stats->busy=r.probe_post_stage!=0;stats->cycles=r.probe_post.cycles;stats->reserved=0;return 0;}stats->stage=r.probes.stage;stats->busy=r.probes.stage!=0;stats->cycles=r.probes.stats.cycles;stats->reserved=0;return 0;});}
// Probe scheduling reads that do not wait for an in-flight recording: they answer from the launch snapshot
// (the state after the previous completed recording) and otherwise behave like the ordinary reads.
int32_t SEVK_CALL sevk_get_probe_stats_snapshot(void* ctx,SevkProbeStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;
    return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{*stats=r.snapshot.probe_stats;return 0;},[&](Renderer& r){*stats=r.probes.stats;stats->ready=r.probes.ready;stats->next_face=r.probes.face;return 0;});}
int32_t SEVK_CALL sevk_get_probe_schedule_stats_snapshot(void* ctx,SevkProbeScheduleStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;
    return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{*stats=r.snapshot.probe_schedule;return 0;},[&](Renderer& r){stats->stage=r.probes.stage;stats->busy=r.probes.stage!=0;stats->cycles=r.probes.stats.cycles;stats->reserved=0;return 0;});}
// Probe configuration queued while a recording is in flight and applied in issue order before the next
// ordinary call (BeginFrame at the latest); otherwise applied at once.
int32_t SEVK_CALL sevk_set_probes_deferred(void* ctx,const SevkProbeConfig* config,uint32_t skip_levels){if(!config)return -1;
    return call_deferrable(ctx,[copy=*config,skip_levels](Renderer& r){r.set_probes(copy,skip_levels);return 0;});}
int32_t SEVK_CALL sevk_readback_probe(void* ctx,uint32_t kind,uint32_t face,uint32_t mip,void* pixels,uint64_t capacity){return call(ctx,[&](Renderer& r){r.readback_probe(kind,face,mip,pixels,capacity);return 0;});}
int32_t SEVK_CALL sevk_init_stock_shadows(void* ctx,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_stock_shadows(data,bytes);return 0;});}
int32_t SEVK_CALL sevk_init_shadow_usage(void* ctx,const void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_shadow_usage(data,bytes);return 0;});}
int32_t SEVK_CALL sevk_readback_shadow(void* ctx,uint32_t cascade,void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.readback_shadow(cascade,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_readback_lighting_input(void* ctx,uint32_t input,void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.readback_lighting_input(input,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_lighting_diagnostics(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){r.set_lighting_diagnostics(enabled);return 0;});}
int32_t SEVK_CALL sevk_set_lighting_diagnostic_sampler(void* ctx,uint32_t mode){return call(ctx,[&](Renderer& r){r.set_lighting_diagnostic_sampler(mode);return 0;});}
int32_t SEVK_CALL sevk_readback_lighting_stage(void* ctx,uint32_t stage,void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.readback_lighting_stage(stage,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_get_shadow_feedback(void* ctx,SevkShadowFeedback* out){if(!out || out->size!=sizeof(*out) || out->abi_version!=SEVK_ABI_VERSION)return -1;return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{*out=r.snapshot.shadow;return 0;},[&](Renderer& r){if(r.recording)throw std::runtime_error("invalid shadow feedback contract");*out=r.shadow_feedback();return 0;});}
int32_t SEVK_CALL sevk_get_shadow_cache_mask(void* ctx,uint32_t* mask){if(!mask)return -1;return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{if(!r.snapshot.cache_valid)return std::nullopt;*mask=r.snapshot.cache_mask;return 0;},[&](Renderer& r){if(r.recording)throw std::runtime_error("invalid shadow cache mask query");*mask=r.shadow_image_mask&((1u<<r.shadow_count)-1);return 0;});}
int32_t SEVK_CALL sevk_init_occlusion(void* ctx,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_occlusion(vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_queue_occlusion(void* ctx,uint64_t token,const SevkOcclusionDraw* queries,uint32_t count){return call_deferrable(ctx,[token,queries_copy=copy_in(queries,count),count](Renderer& r){auto* queries=queries_copy.get();r.queue_occlusion(token,queries,count);return 0;});}
int32_t SEVK_CALL sevk_queue_shadow_occlusion(void* ctx,uint32_t cascade,uint64_t token,const SevkOcclusionDraw* queries,uint32_t count){return call(ctx,[&](Renderer& r){r.queue_shadow_occlusion(cascade,token,queries,count);return 0;});}
int32_t SEVK_CALL sevk_get_shadow_occlusion(void* ctx,uint32_t cascade,SevkOcclusionResult* results,uint32_t capacity,uint32_t* count,uint64_t* token){return call(ctx,[&](Renderer& r){if(cascade>=8 || r.recording || !count || !token || (!results&&capacity))throw std::runtime_error("invalid cascade query result contract");r.collect();auto& state=r.shadow_occlusion[cascade];*count=uint32_t(state.completed.size());*token=state.completed_token;if(*count>capacity)throw std::runtime_error("cascade query result capacity");if(*count)std::memcpy(results,state.completed.data(),*count*sizeof(*results));return 0;});}
int32_t SEVK_CALL sevk_get_occlusion(void* ctx,SevkOcclusionResult* results,uint32_t capacity,uint32_t* count,uint64_t* token){if(!count || !token || (!results && capacity))return -1;
    auto copy=[&](const std::vector<SevkOcclusionResult>& completed,uint64_t completed_token){*count=uint32_t(completed.size());*token=completed_token;if(*count>capacity)throw std::runtime_error("occlusion result capacity too small");if(*count)std::memcpy(results,completed.data(),*count*sizeof(*results));};
    return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{if(r.snapshot.occlusion.size()>capacity)return std::nullopt;copy(r.snapshot.occlusion,r.snapshot.occlusion_token);return 0;},[&](Renderer& r){r.collect();copy(r.occlusion.completed,r.occlusion.completed_token);return 0;});}
int32_t SEVK_CALL sevk_get_occlusion_stats(void* ctx,SevkOcclusionStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){r.collect();*stats=r.occlusion.stats;return 0;});}
int32_t SEVK_CALL sevk_set_shadow_exclusions(void* ctx,const SevkShadowExclusion* exclusions,uint32_t count){return call_deferrable(ctx,[exclusions_copy=copy_in(exclusions,count),count](Renderer& r){auto* exclusions=exclusions_copy.get();if(r.recording || count>8192 || (!exclusions && count))throw std::runtime_error("invalid shadow exclusion batch");std::unordered_set<uint64_t> copied;for(uint32_t i=0;i<count;++i){auto e=exclusions[i];if(e.light>=64 || e.draw>=r.queued_draw_count())throw std::runtime_error("shadow exclusion outside light/draw range");copied.insert((uint64_t(e.light)<<32)|e.draw);}r.spots.exclusions=std::move(copied);return 0;});}
int32_t SEVK_CALL sevk_set_spots(void* ctx,uint32_t resolution,const SevkSpot* spots,uint32_t count){return call_deferrable(ctx,[resolution,spots_copy=copy_in(spots,count),count](Renderer& r){auto* spots=spots_copy.get();r.set_spots(resolution,spots,count);return 0;});}
int32_t SEVK_CALL sevk_set_spot_redraw(void* ctx,uint64_t static_mask,uint64_t dynamic_mask){return call_deferrable(ctx,[static_mask,dynamic_mask](Renderer& r){r.set_spot_redraw(static_mask,dynamic_mask);return 0;});}
int32_t SEVK_CALL sevk_get_spot_stats(void* ctx,SevkSpotStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){*stats=r.spots.stats;return 0;});}
int32_t SEVK_CALL sevk_set_probe_atmosphere(void* ctx,uint64_t id,float intensity,float desaturation,const float* direction){return call_deferrable(ctx,[id,intensity,desaturation,direction_copy=copy_in(direction,3)](Renderer& r){auto* direction=direction_copy.get();if(r.recording || !direction || !std::isfinite(intensity) || intensity<0 || !std::isfinite(desaturation))throw std::runtime_error("invalid probe atmosphere settings");for(uint32_t i=0;i<3;++i)if(!std::isfinite(direction[i]))throw std::runtime_error("nonfinite probe sun direction");r.probes.atmosphere_id=id;r.probes.atmosphere_intensity=intensity;r.probes.atmosphere_desaturation=desaturation;std::memcpy(r.probes.sun_direction,direction,12);return 0;});}
int32_t SEVK_CALL sevk_set_shadow_quality(void* ctx,uint32_t resolution,float bias){return call_deferrable(ctx,[resolution,bias](Renderer& r){if(r.recording || resolution<256 || resolution>4096 || (resolution&(resolution-1)) || !std::isfinite(bias) || bias<0 || bias>1)throw std::runtime_error("invalid shadow quality");r.requested_shadow_resolution=resolution;r.shadow_bias=bias;return 0;});}
int32_t SEVK_CALL sevk_queue_highlights(void* ctx,const SevkHighlightDraw* draws,uint32_t count){return call_deferrable(ctx,[draws_copy=copy_in(draws,count),count](Renderer& r){auto* draws=draws_copy.get();r.queue_highlights(draws,count);return 0;});}
int32_t SEVK_CALL sevk_get_highlight_stats(void* ctx,SevkHighlightStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){*stats=r.highlights.stats;return 0;});}
int32_t SEVK_CALL sevk_set_render_fraction(void* ctx,float fraction){
    // A deferred fraction is what the next resolution read must observe.
    if(ctx&&std::isfinite(fraction)&&fraction>=.25f&&fraction<=1){auto* renderer=static_cast<Renderer*>(ctx);std::lock_guard queue(renderer->deferred_mutex);if(renderer->record_in_flight){std::lock_guard read(renderer->snapshot_mutex);renderer->snapshot.render_fraction=fraction;}}
    // Never captured (Plan 3): Build reads the resolution back right after setting it.
    struct NoCapture{bool previous=Renderer::tl_capturing;NoCapture(){Renderer::tl_capturing=false;}~NoCapture(){Renderer::tl_capturing=previous;}} no_capture;
    return call_deferrable(ctx,[fraction](Renderer& r){if(r.recording || !std::isfinite(fraction) || fraction<.25f || fraction>1)throw std::runtime_error("invalid world render fraction");r.render_fraction=fraction;return 0;});
}
int32_t SEVK_CALL sevk_set_view_clip(void* ctx,float far_plane){return call_deferrable(ctx,[far_plane](Renderer& r){if(!std::isfinite(far_plane)||far_plane<1)throw std::runtime_error("invalid view clip");r.view_far=far_plane;return 0;});}
int32_t SEVK_CALL sevk_restart_guest_history(void* ctx){return call(ctx,[](Renderer& r){r.guest_restart_history();return 0;});}
int32_t SEVK_CALL sevk_invalidate_guest_history(void* ctx){return call(ctx,[&](Renderer& r){r.guest.have_prev=false;r.guest.frame.history_valid=0;r.jitter.reset=true;return 0;});}
// Temporal jitter owner state: pixel x/y, clip x/y, active, phase count, sequence index, frames. force=1 runs it without an upscaler (diagnostics).
int32_t SEVK_CALL sevk_set_timing_reports(void* ctx,uint32_t active){return call(ctx,[&](Renderer& r){if(active>1)throw std::runtime_error("invalid timing report state");r.set_timing_reports(active!=0);return 0;});}
int32_t SEVK_CALL sevk_force_jitter(void* ctx,uint32_t force){return call(ctx,[&](Renderer& r){if(r.recording||force>1)throw std::runtime_error("invalid jitter override");r.jitter.forced=force!=0;r.jitter.reset=true;return 0;});}
int32_t SEVK_CALL sevk_get_jitter(void* ctx,float* state,uint32_t count){return call(ctx,[&](Renderer& r){if(!state||count<8)throw std::runtime_error("jitter state needs 8 floats");const auto& j=r.jitter;float values[8]{j.pixel[0],j.pixel[1],j.ndc[0],j.ndc[1],j.active?1.f:0.f,float(j.phases),float(j.index),float(j.frames)};std::memcpy(state,values,sizeof(values));return 0;});}
int32_t SEVK_CALL sevk_set_display_flags(void* ctx,uint32_t flags){return call(ctx,[&](Renderer& r){uint32_t mask=flags>>16;uint32_t value=flags&0xffffu;if(!mask)r.display_flags=value;else r.display_flags=(r.display_flags&~mask)|(value&mask);return 0;});}
int32_t SEVK_CALL sevk_get_exposure(void* ctx,float* values){return call(ctx,[&](Renderer& r){if(!values)throw std::runtime_error("null exposure output");uint64_t complete=0;check(vkGetSemaphoreCounterValue(r.device,r.timeline,&complete),"query exposure completion");r.exposure_sample(complete);
    values[0]=r.exposure_readback.value[0];values[1]=r.exposure_readback.value[1];values[2]=r.exposure_readback.valid?1.f:0.f;values[3]=0;return 0;});}
int32_t SEVK_CALL sevk_set_hdr_billboards(void* ctx,float ldr_intensity){return call(ctx,[&](Renderer& r){if(!(ldr_intensity>=1.f&&ldr_intensity<=64.f))throw std::runtime_error("invalid HDR billboard intensity");r.hdr_ldr_intensity=ldr_intensity;return 0;});}
int32_t SEVK_CALL sevk_force_hdr_display(void* ctx,uint32_t force){return call(ctx,[&](Renderer& r){if(r.recording||force>1)throw std::runtime_error("invalid HDR display override");r.hdr_display_forced=force!=0;return 0;});}
int32_t SEVK_CALL sevk_get_display_info(void* ctx,SevkDisplayInfo* info){return call(ctx,[&](Renderer& r){if(!info||info->size!=sizeof(*info)||info->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("display info ABI mismatch");*info=r.display_info();return 0;});}
int32_t SEVK_CALL sevk_readback_hdr(void* ctx,void* rgba16f,uint64_t bytes){return call(ctx,[&](Renderer& r){r.readback_hdr(rgba16f,bytes);return 0;});}
int32_t SEVK_CALL sevk_tenant_create_buffer(void* ctx,uint64_t bytes,uint64_t* id){if(!id){global_error="null tenant id";return -1;}return call(ctx,[&](Renderer& r){*id=r.tenant_create_buffer(bytes);return 0;});}
int32_t SEVK_CALL sevk_tenant_create_image(void* ctx,uint32_t width,uint32_t height,uint32_t layers,uint32_t format,uint32_t flags,uint64_t* id){if(!id){global_error="null tenant id";return -1;}return call(ctx,[&](Renderer& r){*id=r.tenant_create_image(width,height,layers,format,flags);return 0;});}
int32_t SEVK_CALL sevk_tenant_create_compute(void* ctx,const void* spirv,uint64_t bytes,const char* entry,uint64_t* id){if(!id){global_error="null tenant id";return -1;}return call(ctx,[&](Renderer& r){*id=r.tenant_create_compute(spirv,bytes,entry);return 0;});}
int32_t SEVK_CALL sevk_tenant_create_raster(void* ctx,const void* vs,uint64_t vs_bytes,const char* vs_entry,const void* ps,uint64_t ps_bytes,const char* ps_entry,uint32_t target_count,const uint32_t* formats,uint64_t* id){if(!id){global_error="null tenant id";return -1;}return call(ctx,[&](Renderer& r){*id=r.tenant_create_raster(vs,vs_bytes,vs_entry,ps,ps_bytes,ps_entry,target_count,formats);return 0;});}
int32_t SEVK_CALL sevk_tenant_create_accel(void* ctx,uint32_t top,uint64_t* id){if(!id){global_error="null tenant id";return -1;}return call(ctx,[&](Renderer& r){*id=r.tenant_create_accel(top);return 0;});}
int32_t SEVK_CALL sevk_tenant_destroy(void* ctx,uint64_t id){return call(ctx,[&](Renderer& r){r.tenant_destroy(id);return 0;});}
int32_t SEVK_CALL sevk_tenant_record(void* ctx,const SevkTenantCommand* commands,uint32_t count,const SevkTenantBinding* bindings,uint32_t binding_count,const void* blob,uint64_t blob_bytes){return call(ctx,[&](Renderer& r){r.tenant_record(commands,count,bindings,binding_count,blob,blob_bytes);return 0;});}
int32_t SEVK_CALL sevk_tenant_readback(void* ctx,uint64_t id,uint32_t layer,uint64_t offset,void* data,uint64_t bytes){return call(ctx,[&](Renderer& r){r.tenant_readback(id,layer,offset,data,bytes);return 0;});}
int32_t SEVK_CALL sevk_tenant_stats(void* ctx,SevkTenantStats* stats){if(!stats){global_error="null tenant stats";return -1;}return call(ctx,[&](Renderer& r){*stats=r.tenant_stats();return 0;});}
int32_t SEVK_CALL sevk_set_hdr_ui(void* ctx,float paper_white,float shoulder,float peak){return call(ctx,[&](Renderer& r){if(!(paper_white>=0.f&&paper_white<=1000.f)||!(shoulder>=0.f&&shoulder<.95f)||!(peak>=0.f&&peak<=1000.f))throw std::runtime_error("invalid HDR UI transform");r.hdr_ui[0]=paper_white;r.hdr_ui[1]=shoulder;r.hdr_ui[2]=peak>0.f?peak:1000.f;return 0;});}
int32_t SEVK_CALL sevk_set_upscale_owner(void* ctx,const char* id){return call(ctx,[&](Renderer& r){(void)r;return Renderer::ngx_set_owner(id);});}
int32_t SEVK_CALL sevk_ngx_configure(uint32_t enabled,uint32_t mode,uint32_t preset,const char* directory){return Renderer::ngx_configure(enabled,mode,preset,directory);}
int32_t SEVK_CALL sevk_ngx_set_sharpness(float sharpness){return Renderer::ngx_set_sharpness(sharpness);}
int32_t SEVK_CALL sevk_register_upscaler(const char* owner,SevkUpscaleCallback callback,void* user,float render_fraction){return Renderer::upscaler_register(owner,callback,user,render_fraction);}
int32_t SEVK_CALL sevk_ngx_status(char* text,uint32_t capacity){return Renderer::ngx_copy_status(text,capacity);}
int32_t SEVK_CALL sevk_ngx_debug(char* text,uint32_t capacity){return Renderer::ngx_copy_debug(text,capacity);}
int32_t SEVK_CALL sevk_fsr_configure(uint32_t enabled,uint32_t mode,float sharpness,const char* directory){return Renderer::fsr_configure(enabled,mode,sharpness,directory);}
int32_t SEVK_CALL sevk_fsr_status(char* text,uint32_t capacity){return Renderer::fsr_copy_status(text,capacity);}
int32_t SEVK_CALL sevk_fsr_debug(char* text,uint32_t capacity){return Renderer::fsr_copy_debug(text,capacity);}
int32_t SEVK_CALL sevk_fg_status(SevkFrameGenStatus* status){return Renderer::fg_copy_status(status);}

static_assert(sizeof(SevkReflexStatus)==56,"Reflex diagnostic ABI packing");
static_assert(sizeof(SevkReflexLatency)==96,"Reflex latency ABI packing");
int32_t SEVK_CALL sevk_reflex_latency(void* ctx,uint64_t epoch,SevkReflexLatency* latency){return call_unlocked(ctx,[&](Renderer& r){
    if(!latency||latency->size!=sizeof(*latency)||latency->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("Reflex latency ABI mismatch");
    *latency={sizeof(*latency),SEVK_ABI_VERSION,epoch};
    std::array<VkLatencyTimingsFrameReportNV,64> reports{};uint32_t count{};
    auto result=r.reflex.timings(epoch,reports,count);if(result!=VK_SUCCESS)return int32_t(result);
    for(uint32_t i=0;i<count;++i){const auto& f=reports[i];if(!f.presentID)continue;
        ++latency->report_count;latency->frame_id=f.presentID;
        latency->sim_start=f.simStartTimeUs;latency->sim_end=f.simEndTimeUs;
        latency->render_start=f.renderSubmitStartTimeUs;latency->render_end=f.renderSubmitEndTimeUs;
        latency->present_start=f.presentStartTimeUs;latency->present_end=f.presentEndTimeUs;
        latency->gpu_start=f.gpuRenderStartTimeUs;latency->gpu_end=f.gpuRenderEndTimeUs;
    }return int32_t(VK_SUCCESS);});}
int32_t SEVK_CALL sevk_reflex_status(void* ctx,SevkReflexStatus* status){return call_unlocked(ctx,[&](Renderer& r){
    if(!status||status->size!=sizeof(*status)||status->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("Reflex status ABI mismatch");
    const auto state=r.reflex.state();
    *status={sizeof(*status),SEVK_ABI_VERSION,r.reflex_extension?1u:0u,r.reflex_version,state.bound?1u:0u,state.configured_mode,
        int32_t(state.result),0,state.epoch,state.sleeps,state.markers};return 0;});}
int32_t SEVK_CALL sevk_reflex_configure(void* ctx,uint64_t epoch,uint32_t mode){return call_unlocked(ctx,[&](Renderer& r){return epoch?int32_t(r.reflex.configure(mode,epoch)):int32_t(VK_ERROR_OUT_OF_DATE_KHR);});}
int32_t SEVK_CALL sevk_reflex_sleep(void* ctx,uint64_t epoch){return call_unlocked(ctx,[&](Renderer& r){return epoch?int32_t(r.reflex.sleep(epoch)):int32_t(VK_ERROR_OUT_OF_DATE_KHR);});}
int32_t SEVK_CALL sevk_reflex_marker(void* ctx,uint64_t epoch,uint64_t id,uint32_t marker){return call_unlocked(ctx,[&](Renderer& r){return epoch?int32_t(r.reflex.mark(id,marker,epoch)):int32_t(VK_ERROR_OUT_OF_DATE_KHR);});}
int32_t SEVK_CALL sevk_reflex_bind_output(void* ctx,const SevkReflexOutput* output){return call_unlocked(ctx,[&](Renderer& r){
    // A refused rebind cannot leave an older token active on this thread.
    sevk_reflex::bind_output(&r,{});
    if(!output||output->size!=sizeof(*output)||output->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("Reflex output ABI mismatch");
    if(!output->parent_id){if(output->epoch||output->output_ordinal||output->generation)return int32_t(VK_ERROR_INITIALIZATION_FAILED);sevk_reflex::bind_output(&r,{});return int32_t(VK_SUCCESS);}
    auto state=r.reflex.state();
    if(!state.bound||state.version<3)return int32_t(VK_ERROR_EXTENSION_NOT_PRESENT);
    if(!output->epoch||output->epoch!=state.epoch)return int32_t(VK_ERROR_OUT_OF_DATE_KHR);
    if(!output->generation||state.configured_mode==UINT32_MAX)return int32_t(VK_ERROR_INITIALIZATION_FAILED);
    sevk_reflex::bind_output(&r,{output->epoch,output->parent_id,output->output_ordinal,output->generation});return int32_t(VK_SUCCESS);});}
int32_t SEVK_CALL sevk_reflex_retire(void* ctx,uint64_t epoch){return call(ctx,[&](Renderer& r){
    auto state=r.reflex.state();
    if(!epoch||epoch!=state.epoch)return int32_t(VK_ERROR_OUT_OF_DATE_KHR);
    if(!state.bound)return int32_t(VK_ERROR_EXTENSION_NOT_PRESENT);
    if(r.recording)throw std::runtime_error("Reflex retirement requires a closed frame");
    r.end_uploads();r.join_present();
    auto result=r.reflex_submissions.clear([&](VkQueue target,const VkSubmitInfo2& submit){return vkQueueSubmit2(target,1,&submit,VK_NULL_HANDLE);});
    if(result!=VK_SUCCESS)return int32_t(result);
    // Rebind the same borrowed swapchain to retire every prior thread/closure
    // token, reset pacing, and leave a fresh, unconfigured epoch for reactivation.
    result=r.reflex.retire(epoch);if(result!=VK_SUCCESS)return int32_t(result);
    r.reflex_frame={};r.reflex_deferred_primary=false;sevk_reflex::bind_output(&r,{});
    return int32_t(VK_SUCCESS);});}
int32_t SEVK_CALL sevk_resolve_render_resolution(void* ctx,uint32_t width,uint32_t height,uint32_t* render_width,uint32_t* render_height,float* fraction){
    if(!width || !height || !render_width || !render_height || !fraction)return -1;
    auto resolve=[&](float value){*render_width=std::max(1u,uint32_t(std::lround(width*value)));*render_height=std::max(1u,uint32_t(std::lround(height*value)));*fraction=value;};
    // While recording, an active upscaler's fraction is computed from its request (no wait), published in the
    // snapshot and applied to render_fraction by a deferred call before the next frame opens.
    return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{
        if(auto upscaled=Renderer::upscaler_fraction()){float value=*upscaled;r.snapshot.render_fraction=value;
            r.deferred.push_back({[value](Renderer& renderer){renderer.render_fraction=value;return 0;},false});resolve(value);return 0;}
        resolve(r.snapshot.render_fraction);return 0;},[&](Renderer& r){
        if(r.recording)throw std::runtime_error("cannot resolve world resolution during recording");
        r.ngx_apply_scale();r.fsr_apply_scale();r.upscaler_apply_scale();resolve(r.render_fraction);return 0;
    });
}
int32_t SEVK_CALL sevk_get_resolution_stats(void* ctx,SevkResolutionStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{*stats=r.snapshot.resolution;return 0;},[&](Renderer& r){r.collect();*stats=r.resolution_stats;return 0;});}
uint32_t SEVK_CALL sevk_guest_features(void){return 4294967295u;}
int32_t SEVK_CALL sevk_get_job_stats(SevkJobStats* stats,uint32_t reset_max){
    if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION){global_error="job stats ABI mismatch";return -1;}
    static_assert(sevk_jobs::KindSlots==12);auto snapshot=sevk_jobs::shared().snapshot(reset_max!=0);
    stats->workers=snapshot.workers;stats->stage_threads=snapshot.stage_threads;stats->peak_queued=snapshot.peak_queued;stats->kind_count=sevk_jobs::KindCount;stats->reserved[0]=stats->reserved[1]=0;
    for(uint32_t k=0;k<sevk_jobs::KindSlots;++k){const auto& from=snapshot.kinds[k];stats->kinds[k]={from.jobs,from.helped,from.wait_ns,from.max_wait_ns,from.run_ns};}
    return 0;
}
int32_t SEVK_CALL sevk_set_stage_bindings(void* ctx,const SevkStageBindings* rows,uint32_t count){
    return call(ctx,[&](Renderer& r){r.set_stage_bindings(rows,count);return 0;});
}
int32_t SEVK_CALL sevk_get_stage_binding_state(void* ctx,SevkStageBindingState* state){
    return call(ctx,[&](Renderer& r){r.stage_binding_state(state);return 0;});
}
int32_t SEVK_CALL sevk_guest_frame_environment(void* ctx,const SevkGuestEnvironment* environment){
    if(!environment || environment->size!=sizeof(*environment) || environment->abi_version!=SEVK_ABI_VERSION || environment->reserved || environment->pad)return -1;
    const auto copied=*environment;
    return call(ctx,[&](Renderer& r){r.guest_frame_environment(copied);return 0;});
}
uint32_t SEVK_CALL sevk_guest_product_demand_version(void){return 1;}
int32_t SEVK_CALL sevk_guest_required_products(void* ctx){
    return call(ctx,[](Renderer& r){return int32_t((r.ngx_active()||r.fsr_active()||(r.display_flags&4)||r.fg_generating.load()?33u:0u) | (r.gbuffer_velocity_probe?1u:0u));});
}
int32_t SEVK_CALL sevk_guest_product_demand_state(void* ctx,SevkGuestProductDemandState* state){
    if(!state || state->size!=sizeof(*state) || state->abi_version!=1)return -1;
    return call(ctx,[&](Renderer& r){
        state->resource_epoch=r.guest.demand_epoch;state->frame_index=r.guest.demand_frame;
        state->products=r.guest.demand_products;
        state->valid=r.guest.demand_valid && r.guest.demand_frame==uint32_t(r.stats.submitted_frames);
        state->motion_wanted=r.object_motion_wanted();return 0;
    });
}
int32_t SEVK_CALL sevk_guest_product_demand(void* ctx,const SevkGuestProductDemand* demand){
    static_assert(sizeof(SevkGuestProductDemand)==32,"guest demand packet is 32 bytes");
    if(!demand || demand->size!=sizeof(*demand) || demand->abi_version!=1 ||
        (demand->products&~127u) || demand->reserved[0] || demand->reserved[1])return -1;
    const auto copied=*demand;
    return call(ctx,[&](Renderer& r){r.guest_product_demand(copied);return 0;});
}
int32_t SEVK_CALL sevk_guest_execution_status(void* ctx,SevkGuestExecutionStatus* status){
    if(!status || status->size!=sizeof(*status) || status->abi_version!=SEVK_ABI_VERSION)return -1;
    return call(ctx,[&](Renderer& r){
        auto found=r.guest.pipelines.find(status->pipeline);
        status->active=found!=r.guest.pipelines.end();status->executions=0;status->last_frame=UINT32_MAX;status->last_completion=0;
        check(vkGetSemaphoreCounterValue(r.device,r.timeline,&status->completed_timeline),"query guest execution completion");
        if(found!=r.guest.pipelines.end()){status->executions=found->second.executions;status->last_frame=found->second.last_frame;status->last_completion=found->second.last_completion;}
        return 0;
    });
}
int32_t SEVK_CALL sevk_guest_resource_command(void* ctx,const SevkGuestResourceCommand* command){
    if(!command || command->size!=sizeof(*command) || command->abi_version!=SEVK_ABI_VERSION)return -1;
    const auto copied=*command;
    return call(ctx,[&](Renderer& r){r.guest_resource_command(copied);return 0;});
}
int32_t SEVK_CALL sevk_guest_depth_views(void* ctx,const uint64_t* images,const float* matrices,uint32_t count){
    return call_deferrable(ctx,[images_copy=copy_in(images,count),matrices_copy=copy_in(matrices,uint64_t(count)*16),count](Renderer& r){auto* images=images_copy.get();auto* matrices=matrices_copy.get();r.guest_depth_views(images,matrices,count);return 0;});
}
int32_t SEVK_CALL sevk_far_sun(void* ctx,const float* matrix,uint32_t resolution,uint32_t target,uint32_t piece){
    if(!matrix)return -1;
    return call_deferrable(ctx,[matrix_copy=copy_in(matrix,16),resolution,target,piece](Renderer& r){r.set_far_sun(matrix_copy.get(),resolution,target,piece);return 0;});
}
uint32_t SEVK_CALL sevk_guest_depth_ready(void* ctx){
    uint32_t ready=0;call(ctx,[&](Renderer& r){ready=r.guest.depth_ready;return 0;});return ready;
}
int32_t SEVK_CALL sevk_guest_reset(void* ctx){return call(ctx,[](Renderer& r){r.guest.passes.clear();r.guest.demand_valid=false;r.guest.has_early_owned=r.guest.has_global_clear=r.guest.has_solid=r.guest.has_simulation=false;r.clear_stage_bindings();++r.guest.catalog_epoch;return 0;});}
uint32_t SEVK_CALL sevk_guest_catalog_mask(void* ctx){uint32_t mask=0;call(ctx,[&](Renderer& r){VkImageView v{};VkImage i{};uint32_t w{},h{};for(uint32_t b=0;b<3;b++)if(r.guest_catalog_view(0xFFFF00000000000Aull+b,v,i,w,h))mask|=1u<<b;return 0;});return mask;}
int32_t SEVK_CALL sevk_guest_create_pipeline(void* ctx,const void* vs,uint64_t vs_bytes,const char* vs_entry,const void* ps,uint64_t ps_bytes,const char* ps_entry,uint64_t* pipeline){
    return call(ctx,[&](Renderer& r){if(!pipeline)throw std::runtime_error("null guest pipeline");*pipeline=r.guest_create_pipeline(vs,vs_bytes,vs_entry,ps,ps_bytes,ps_entry);return 0;});
}
int32_t SEVK_CALL sevk_guest_create_image(void* ctx,uint64_t id,uint32_t width,uint32_t height,uint32_t depth,uint32_t format){
    return call(ctx,[&](Renderer& r){r.guest_create_image(id,width,height,depth,format);return 0;});
}
int32_t SEVK_CALL sevk_guest_update_image(void* ctx,uint64_t id,const void* data,uint64_t bytes){
    return call(ctx,[&](Renderer& r){r.guest_update_image(id,data,bytes);return 0;});
}
int32_t SEVK_CALL sevk_guest_submit(void* ctx,const SevkGuestPass* passes,uint32_t count){
    return call(ctx,[&](Renderer& r){r.guest_submit(passes,count);return 0;});
}
int32_t SEVK_CALL sevk_guest_submit_instanced(void* ctx,const SevkGuestPass* pass,uint32_t vertices,uint32_t instances){
    return call(ctx,[&](Renderer& r){
        if(!vertices || vertices%3 || vertices>3072 || instances>16000000u/vertices)throw std::runtime_error("invalid guest instance count");
        if(instances)r.guest_submit(pass,1,vertices,instances);return 0;});
}
int32_t SEVK_CALL sevk_guest_submit_geometry(void* ctx,const SevkGuestPass* pass,uint32_t vertices,uint32_t instances){
    return call(ctx,[&](Renderer& r){
        if(!vertices || vertices%3 || vertices>3072 || instances>16000000u/vertices)throw std::runtime_error("invalid guest instance count");
        if(instances)r.guest_submit(pass,1,vertices,instances,true);return 0;});
}
int32_t SEVK_CALL sevk_guest_submit_simulation(void* ctx,const SevkGuestPass* pass){
    return call(ctx,[&](Renderer& r){
        if(!pass || pass->height!=1 || !pass->width)throw std::runtime_error("a guest simulation has one row of threads");
        auto pipeline=r.guest.pipelines.find(pass->pipeline);auto state=r.guest.images.find(pass->storage);
        if(pipeline==r.guest.pipelines.end() || !pipeline->second.simulation || state==r.guest.images.end() || !state->second.state)throw std::runtime_error("a guest simulation writes one lasting buffer");
        if((uint64_t(pass->width)+pipeline->second.group_x-1)/pipeline->second.group_x>65535)throw std::runtime_error("too many guest simulation threads");
        r.guest_submit(pass,1,0,0,false,true);return 0;});
}
int32_t SEVK_CALL sevk_guest_create_pipeline2(void* ctx,const void* vs,uint64_t vs_bytes,const char* vs_entry,const void* ps,uint64_t ps_bytes,const char* ps_entry,uint32_t contract,uint64_t* pipeline){
    return call(ctx,[&](Renderer& r){if(!pipeline || contract<1 || contract>2)throw std::runtime_error("invalid extended guest pipeline");*pipeline=r.guest_create_pipeline(vs,vs_bytes,vs_entry,ps,ps_bytes,ps_entry,contract);return 0;});
}
int32_t SEVK_CALL sevk_guest_submit2(void* ctx,const SevkGuestPass2* passes,uint32_t count){
    return call(ctx,[&](Renderer& r){r.guest_submit2(passes,count);return 0;});
}
int32_t SEVK_CALL sevk_guest_readback(void* ctx,uint64_t id,void* rgba,uint64_t bytes){
    return call(ctx,[&](Renderer& r){r.guest_readback(id,rgba,bytes);return 0;});
}
int32_t SEVK_CALL sevk_guest_replay_now(void* ctx,uint32_t mark){
    return call(ctx,[&](Renderer& r){if(r.recording || mark<1 || mark>6)throw std::runtime_error("guest replay unavailable");r.immediate([&](VkCommandBuffer cmd){if(r.guest.has_global_clear)r.guest_replay(cmd,0);if(mark==1)r.guest_simulate(cmd);r.guest_replay(cmd,mark);});return 0;});
}
uint64_t SEVK_CALL sevk_guest_replay_count(void* ctx){uint64_t count=0;call(ctx,[&](Renderer& r){count=r.guest.replay_count;return 0;});return count;}
int32_t SEVK_CALL sevk_get_guest_frame(void* ctx, SevkGuestFrame* frame){if(!frame || frame->size < sizeof(SevkGuestFrame) || frame->abi_version != SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){r.guest_refresh_frame();*frame=r.guest.frame;frame->size=sizeof(SevkGuestFrame);frame->abi_version=SEVK_ABI_VERSION;return 0;});}
// Ray capabilities and options are guarded by ray.mutex alone, so they do not wait for recording (SE-RT queries
// the capabilities every frame).
int32_t SEVK_CALL sevk_get_ray_capabilities(void* ctx, SevkRayCapabilities* caps){if(!caps)return -1;if(!ctx)ctx=active_context;return call_unlocked(ctx,[&](Renderer& r){return r.get_ray_capabilities(caps);});}
int32_t SEVK_CALL sevk_set_ray_options(void* ctx, const SevkRayOptions* options){if(!options)return -1;if(!ctx)ctx=active_context;return call_unlocked(ctx,[&](Renderer& r){return r.set_ray_options(*options);});}
int32_t SEVK_CALL sevk_set_postprocess(void* ctx,const SevkPostprocessConfig* config){if(!config)return -1;return call_deferrable(ctx,[config_copy=*config](Renderer& r){auto* config=&config_copy;r.set_postprocess(*config);return 0;});}
int32_t SEVK_CALL sevk_get_postprocess_stats(void* ctx,SevkPostprocessStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){*stats=r.post.stats;return 0;});}
int32_t SEVK_CALL sevk_queue_environment(void* ctx,const SevkEnvironmentDraw* draws,uint32_t count){return call_deferrable(ctx,[draws_copy=copy_in(draws,count),count](Renderer& r){auto* draws=draws_copy.get();r.queue_environment(draws,count);return 0;});}
int32_t SEVK_CALL sevk_get_environment_stats(void* ctx,SevkEnvironmentStats* stats){if(!stats || stats->size!=sizeof(*stats) || stats->abi_version!=SEVK_ABI_VERSION)return -1;return call(ctx,[&](Renderer& r){*stats=r.environment.stats;stats->luts=r.environment.luts.size();return 0;});}

int32_t SEVK_CALL sevk_upload_foliage(void* ctx,uint64_t id,const SevkFoliagePoint* points,uint32_t count){return call(ctx,[&](Renderer& r){if(count>4000000)throw std::runtime_error("foliage buffer exceeds point limit");uint32_t indices[3]{};r.upload_world_mesh(id,points,count,indices,3,16);r.world.meshes.at(id).index_count=count;return 0;});}
int32_t SEVK_CALL sevk_apply_foliage(void* ctx,const SevkFoliageUpload* uploads,uint32_t count,const SevkFoliagePoint* points,uint64_t point_count,const uint64_t* removes,uint32_t remove_count){
    if(count>1000000||remove_count>1000000||point_count>(1ull<<28)){global_error="foliage batch too large";return -1;}
    return call_deferrable(ctx,[u=copy_in(uploads,count),count,p=copy_in(points,point_count),point_count,rm=copy_in(removes,remove_count),remove_count](Renderer& r){r.apply_foliage(u.get(),count,p.get(),point_count,rm.get(),remove_count);return 0;});}
int32_t SEVK_CALL sevk_queue_foliage(void* ctx,const SevkFoliageDraw* draws,uint32_t count,const void* table,uint32_t bytes){return call_deferrable(ctx,[draws_copy=copy_in(draws,count),count,table_copy=copy_bytes(table,bytes),bytes](Renderer& r){auto* draws=draws_copy.get();const void* table=table_copy.get();r.queue_foliage(draws,count,table,bytes);return 0;});}

int32_t SEVK_CALL sevk_init_transparency(void* ctx,uint32_t id,const void* vs,uint64_t vb,const void* ps,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_transparency(id,vs,vb,ps,pb);return 0;});}
int32_t SEVK_CALL sevk_queue_transparency(void* ctx,const SevkTransparentDraw* draws,uint32_t count){
    // Glass geometry carries constant and instance pointers; deferral owns copies.
    struct Owned {std::vector<SevkTransparentDraw> draws;std::vector<std::vector<uint8_t>> bytes;};auto owned=std::make_shared<Owned>();
    if(draws&&count<=8192){owned->draws.assign(draws,draws+count);owned->bytes.reserve(size_t(count)*2);for(auto& d:owned->draws){auto& g=d.geometry;
        if(g.object_constants&&g.object_bytes<=65536){auto* p=static_cast<const uint8_t*>(g.object_constants);g.object_constants=owned->bytes.emplace_back(p,p+g.object_bytes).data();}
        if(g.pipeline%5>=2&&g.instances&&g.instance_count&&g.instance_count<=1000000){auto* p=static_cast<const uint8_t*>(g.instances);g.instances=owned->bytes.emplace_back(p,p+uint64_t(g.instance_count)*64).data();}}}
    return call_deferrable(ctx,[owned,count,null=!draws](Renderer& r){r.queue_transparency(null?nullptr:owned->draws.data(),count);return 0;});
}
int32_t SEVK_CALL sevk_get_transparency_stats(void* ctx,SevkTransparencyStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("invalid transparency stats");*stats=r.transparency.stats;return 0;});}

int32_t SEVK_CALL sevk_set_billboard_projections(void* ctx,const float* matrices){if(!matrices)return -1;return call_deferrable(ctx,[matrices_copy=copy_in(matrices,512)](Renderer& r){auto* matrices=matrices_copy.get();if(r.recording)throw std::runtime_error("billboard projection during frame");for(uint32_t i=0;i<512;++i)if(!std::isfinite(matrices[i]))throw std::runtime_error("nonfinite billboard projection");std::memcpy(r.transparency.custom_projections,matrices,2048);return 0;});}
int32_t SEVK_CALL sevk_queue_billboards(void* ctx,const SevkBillboardDraw* draws,uint32_t count){return call_deferrable(ctx,[draws_copy=copy_in(draws,count),count](Renderer& r){auto* draws=draws_copy.get();if(r.recording||count>32768||(!draws&&count))throw std::runtime_error("invalid billboard batch");for(uint32_t i=0;i<count;++i)if(draws[i].flags>63||draws[i].bucket>4||!r.textures.count(draws[i].texture))throw std::runtime_error("invalid billboard material/bucket");r.transparency.billboard_draws.clear();if(count)r.transparency.billboard_draws.assign(draws,draws+count);return 0;});}

int32_t SEVK_CALL sevk_init_particles(void* ctx,uint32_t stage,const void* spv,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_particles(stage,spv,bytes);return 0;});}
int32_t SEVK_CALL sevk_queue_particles(void* ctx,const void* data,uint32_t count,uint32_t bytes,uint64_t atlas,uint32_t reset){return call_deferrable(ctx,[data_copy=copy_bytes(data,bytes),count,bytes,atlas,reset](Renderer& r){const void* data=data_copy.get();if(r.recording||count>1024||bytes!=count*464||(!data&&count)||reset>1||(count&&!r.world.arrays.count(atlas)))throw std::runtime_error("invalid particle emitter batch/atlas");r.particles.packet.clear();if(bytes){auto* p=static_cast<const uint8_t*>(data);r.particles.packet.assign(p,p+bytes);}r.particles.count=count;r.particles.atlas=atlas;r.particles.reset|=reset!=0;r.particles.queued=count!=0||r.particles.initialized&&(atlas!=0||reset!=0);return 0;});}
int32_t SEVK_CALL sevk_set_render_limits(void* ctx,uint32_t particles,uint32_t point_lights,uint32_t shadowed_spots){return call_deferrable(ctx,[particles,point_lights,shadowed_spots](Renderer& r){
    if(r.recording||!render_limits::valid(particles,point_lights,shadowed_spots))throw std::runtime_error("invalid render limits");
    r.set_particle_capacity(particles);r.point_light_limit=point_lights;r.shadowed_spot_limit=shadowed_spots;return 0;});}
int32_t SEVK_CALL sevk_get_render_limits(void* ctx,uint32_t* particles,uint32_t* point_lights,uint32_t* shadowed_spots){if(!particles||!point_lights||!shadowed_spots)return -1;return call(ctx,[&](Renderer& r){*particles=r.particles.capacity;*point_lights=r.point_light_limit;*shadowed_spots=r.shadowed_spot_limit;return 0;});}
int32_t SEVK_CALL sevk_get_particle_stats(void* ctx,SevkParticleStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("invalid particle stats");*stats=r.particles.stats;return 0;});}
int32_t SEVK_CALL sevk_readback_particle_buffer(void* ctx,const SevkParticleReadback* request){if(!request)return -1;return call(ctx,[&](Renderer& r){r.readback_particle_buffer(*request);return 0;});}

int32_t SEVK_CALL sevk_init_decals(void* ctx,uint32_t role,const void* vertex,uint64_t vb,const void* pixel,uint64_t pb){return call(ctx,[&](Renderer& r){r.init_decals(role,vertex,vb,pixel,pb);return 0;});}
int32_t SEVK_CALL sevk_queue_decals(void* ctx,const SevkDecalDraw* draws,uint32_t count){return call_deferrable(ctx,[draws_copy=copy_in(draws,count),count](Renderer& r){auto* draws=draws_copy.get();if(r.recording||(!draws&&count))throw std::runtime_error("invalid decal batch");for(uint32_t i=0;i<count;++i){auto& d=draws[i];if(d.size!=sizeof(d)||d.role>8||!r.decals.pipelines[d.role])throw std::runtime_error("invalid decal role/layout");for(uint64_t texture:{d.alpha,d.color,d.normal,d.extensions})if(!r.textures.count(texture))throw std::runtime_error("missing decal texture");}r.decals.draws.clear();if(count)r.decals.draws.assign(draws,draws+count);return 0;});}

int32_t SEVK_CALL sevk_queue_flares(void* ctx,const float* matrix,const SevkFlareQuery* queries,uint32_t count){return call(ctx,[&](Renderer& r){if(r.recording||count>4096||(!queries&&count)||!matrix)throw std::runtime_error("invalid flare query packet");for(uint32_t i=0;i<count;++i)if(!std::isfinite(queries[i].position[0])||!std::isfinite(queries[i].position[1])||!std::isfinite(queries[i].position[2])||!std::isfinite(queries[i].radius)||queries[i].radius<0)throw std::runtime_error("nonfinite flare query");std::memcpy(r.flares.projection,matrix,64);r.flares.raster_packet.clear();r.flares.packet.clear();if(count)r.flares.packet.assign(queries,queries+count);return 0;});}
int32_t SEVK_CALL sevk_queue_flare_raster(void* ctx,const SevkFlareRasterQuery* queries,uint32_t count){return call_deferrable(ctx,[queries_copy=copy_in(queries,count),count](Renderer& r){auto* queries=queries_copy.get();
    if(r.recording||count>4096||(!queries&&count))throw std::runtime_error("invalid raster flare packet");
    for(uint32_t i=0;i<count;++i){const auto& q=queries[i];for(float v:q.center)if(!std::isfinite(v))throw std::runtime_error("nonfinite raster flare center");for(float v:q.half_extent)if(!std::isfinite(v)||v<0)throw std::runtime_error("invalid raster flare extent");if(!std::isfinite(q.area)||q.area<=0)throw std::runtime_error("invalid raster flare normalization");}
    r.flares.packet.clear();r.flares.raster_packet.clear();if(count)r.flares.raster_packet.assign(queries,queries+count);return 0;
});}
int32_t SEVK_CALL sevk_get_flare_results(void* ctx,SevkFlareResult* results,uint32_t capacity,uint32_t* count){if(!count||(!results&&capacity)||capacity>4096)return -1;
    auto copy=[&](const auto& completed){*count=std::min(capacity,uint32_t(completed.size()));if(*count)std::memcpy(results,completed.data(),*count*sizeof(*results));};
    return call_snapshot(ctx,[&](Renderer& r)->std::optional<int32_t>{copy(r.snapshot.flares);return 0;},[&](Renderer& r){copy(r.flares.completed);return 0;});}

int32_t SEVK_CALL sevk_set_parallel_cascades(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("cascade recording policy cannot change while recording");r.world.parallel_cascades=enabled!=0;return 0;});}
int32_t SEVK_CALL sevk_get_cascade_record_stats(void* ctx,SevkCascadeRecordStats* stats){return call(ctx,[&](Renderer& r){if(!stats || stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("cascade record stats ABI mismatch");*stats={sizeof(*stats),SEVK_ABI_VERSION,r.world.parallel_cascades?1u:0u,r.world.cascade_tasks,r.world.cascade_task_commands};return 0;});}

int32_t SEVK_CALL sevk_init_light_tiles(void* ctx,const void* spirv,uint64_t bytes){return call(ctx,[&](Renderer& r){r.init_light_tiles(spirv,bytes);return 0;});}
int32_t SEVK_CALL sevk_set_light_tiles(void* ctx,uint32_t enabled){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("light tile policy cannot change while recording");bool value=enabled!=0;if(value!=r.light_tiles.requested){r.light_tiles.requested=value;++r.light_tiles.epoch;r.light_tiles.stats.have_result=0;r.light_tiles.stats.completed_frame=r.light_tiles.stats.assignments=r.light_tiles.stats.full_assignments=0;}return 0;});}
int32_t SEVK_CALL sevk_get_shading_rate_stats(void* ctx,SevkShadingRateStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("shading rate stats ABI mismatch");
    const auto& s=r.shading_rate;*stats=SevkShadingRateStats{sizeof(SevkShadingRateStats),SEVK_ABI_VERSION,s.supported?1u:0u,s.enabled?1u:0u,s.texel,s.ready?1u:0u,s.threshold,0,s.stats.built_frames,s.stats.attached_frames,{s.stats.tiles[0],s.stats.tiles[1],s.stats.tiles[2],s.stats.tiles[3]}};return 0;});}
int32_t SEVK_CALL sevk_set_shading_rate(void* ctx,uint32_t enabled,float threshold){return call(ctx,[&](Renderer& r){if(r.recording)throw std::runtime_error("shading rate changed while recording");auto& s=r.shading_rate;
    if(threshold>0&&threshold<1)s.threshold=threshold;bool on=enabled&&s.supported;if(on&&!s.enabled)s.ready=false;s.enabled=on;return 0;});}
int32_t SEVK_CALL sevk_get_light_tile_stats(void* ctx,SevkLightTileStats* stats){return call(ctx,[&](Renderer& r){if(!stats||stats->size!=sizeof(*stats)||stats->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("light tile stats ABI mismatch");*stats=r.light_tiles.stats;return 0;});}
#include "native_pass_exports.inc"
#include "old_cells_exports.inc"
#include "voxel_cells_exports.inc"
int32_t SEVK_CALL sevk_critical_slow_recordings(void* ctx,SevkSlowRecording* out,uint32_t capacity,uint32_t* written){
    return call_unlocked(ctx,[&](Renderer& r){if(!written||(capacity&&!out))throw std::runtime_error("invalid slow recording buffer");*written=r.critical.take_slow(out,capacity);return 0;});}
int32_t SEVK_CALL sevk_critical_begin(void* ctx,uint32_t stride){return call(ctx,[&](Renderer& r){if(r.recording||stride>1024)throw std::runtime_error("invalid critical sample stride");r.critical.begin(stride);return 0;});}
// Tickets travel with a managed launch record. Profiling handoff uses only the
// profiler mutex: waiting on the API/recording gate here would serialize the
// workload whose overlap the diagnostic is meant to measure.
int32_t SEVK_CALL sevk_critical_stage(void* ctx,uint32_t operation,uint32_t stride,uint64_t* ticket){
    return call_unlocked(ctx,[&](Renderer& r){
        if(!ticket)throw std::runtime_error("missing critical ticket");
        switch(operation){
            case 0:*ticket=r.critical.begin(stride);break;
            case 1:r.critical.detach();break;
            case 2:r.critical.launch(*ticket);break;
            case 3:r.critical.discard(*ticket);break;
            default:throw std::runtime_error("invalid critical stage");
        }
        return 0;
    });
}
int32_t SEVK_CALL sevk_critical_profile(void* ctx,SevkCriticalProfile* profile){return call(ctx,[&](Renderer& r){if(!profile||profile->size!=sizeof(*profile)||profile->abi_version!=SEVK_ABI_VERSION)throw std::runtime_error("critical profile ABI mismatch");*profile=r.critical.snapshot();return 0;});}
