#pragma once
// Batched descriptor writes (SE_VULKAN_DESCRIPTOR_BATCH, default on; =0 restores immediate vkUpdateDescriptorSets).
// Every vkUpdateDescriptorSets in the renderer goes through update() (via the wrapper macro in renderer.cpp): plain
// writes (no copies, no pNext) are copied into a per-thread queue instead of reaching the driver. The queue goes out
// as one vkUpdateDescriptorSets call before anything that consumes or frees a set: a bind, a free or pool
// reset/destroy, ending a command buffer, a queue submit, and every job/stage hand-off (sevk_jobs::handoff), so a set
// written on one thread is complete before another thread can record or free it. Writes keep their order, so the
// result matches immediate writes exactly; anything not queued flushes the queue first.
// Included after the wrapper macros in renderer.cpp; the driver entry point is called as (::vkUpdateDescriptorSets)
// so the wrapper does not recurse.
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <vector>

namespace descriptor_batch {
inline bool enabled(){static const bool value=[]{const char* v=std::getenv("SE_VULKAN_DESCRIPTOR_BATCH");return !(v&&v[0]=='0'&&!v[1]);}();return value;}
enum Kind:uint8_t {BufferInfo,ImageInfo,TexelInfo};
struct Queue {
    VkDevice device{};std::vector<VkWriteDescriptorSet> writes;std::vector<std::pair<Kind,uint32_t>> at;
    std::vector<VkDescriptorBufferInfo> buffers;std::vector<VkDescriptorImageInfo> images;std::vector<VkBufferView> texels;
};
inline thread_local Queue queue;
// Writes queued on all threads; a pool reset or free that sees writes queued elsewhere reports it once (diagnostic).
inline std::atomic<int64_t> pending_total{0};
inline void driver_update(VkDevice device,uint32_t n,const VkWriteDescriptorSet* writes,uint32_t copy_n,const VkCopyDescriptorSet* copies){
    critical_profile::api(critical_profile::DescriptorApi,[&]{return (::vkUpdateDescriptorSets)(device,n,writes,copy_n,copies);});}
inline void flush(){
    auto& q=queue;if(q.writes.empty())return;
    // The info arrays no longer grow: point each write at its entries.
    for(size_t i=0;i<q.writes.size();++i){auto [kind,first]=q.at[i];auto& w=q.writes[i];
        if(kind==ImageInfo)w.pImageInfo=&q.images[first];else if(kind==TexelInfo)w.pTexelBufferView=&q.texels[first];else w.pBufferInfo=&q.buffers[first];}
    uint32_t n=uint32_t(q.writes.size());SEVK_DESCRIPTOR_SITE("flush",n);driver_update(q.device,n,q.writes.data(),0,nullptr);
    pending_total.fetch_sub(int64_t(n),std::memory_order_relaxed);q.writes.clear();q.at.clear();q.buffers.clear();q.images.clear();q.texels.clear();
}
// Called (after this thread's flush) before a pool reset/free or resource destruction.
inline void release_point(const char* what){
    if(!enabled())return;int64_t other=pending_total.load(std::memory_order_relaxed);
    static std::atomic<int> reported{0};if(other>0&&reported.fetch_add(1)<4)std::fprintf(stderr,"descriptor batch: %s while %lld writes are queued on other threads\n",what,(long long)other);}
inline bool queueable(const VkWriteDescriptorSet& w){
    if(w.pNext||!w.descriptorCount)return false;
    switch(w.descriptorType){
        case VK_DESCRIPTOR_TYPE_SAMPLER:case VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER:case VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE:case VK_DESCRIPTOR_TYPE_STORAGE_IMAGE:case VK_DESCRIPTOR_TYPE_INPUT_ATTACHMENT:return w.pImageInfo!=nullptr;
        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC:case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC:return w.pBufferInfo!=nullptr;
        case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER:case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER:return w.pTexelBufferView!=nullptr;
        default:return false;}
}
inline void enqueue(VkDevice device,const VkWriteDescriptorSet& w){
    auto& q=queue;if(q.device!=device){flush();q.device=device;}
    VkWriteDescriptorSet copy=w;copy.pImageInfo=nullptr;copy.pBufferInfo=nullptr;copy.pTexelBufferView=nullptr;
    switch(w.descriptorType){
        case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER:case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER:case VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC:case VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC:
            q.at.emplace_back(BufferInfo,uint32_t(q.buffers.size()));q.buffers.insert(q.buffers.end(),w.pBufferInfo,w.pBufferInfo+w.descriptorCount);break;
        case VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER:case VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER:
            q.at.emplace_back(TexelInfo,uint32_t(q.texels.size()));q.texels.insert(q.texels.end(),w.pTexelBufferView,w.pTexelBufferView+w.descriptorCount);break;
        default:q.at.emplace_back(ImageInfo,uint32_t(q.images.size()));q.images.insert(q.images.end(),w.pImageInfo,w.pImageInfo+w.descriptorCount);break;}
    q.writes.push_back(copy);pending_total.fetch_add(1,std::memory_order_relaxed);
}
// The wrapper's entry point: queue plain writes, otherwise flush and call the driver now.
inline void update(VkDevice device,uint32_t n,const VkWriteDescriptorSet* writes,uint32_t copy_n,const VkCopyDescriptorSet* copies){
    if(enabled()&&!copy_n){bool all=true;for(uint32_t i=0;i<n&&all;++i)all=queueable(writes[i]);
        if(all){for(uint32_t i=0;i<n;++i)enqueue(device,writes[i]);return;}}
    flush();driver_update(device,n,writes,copy_n,copies);
}
// Exported calls flush before they return (and before releasing the API lock), so no queued write outlives the call.
struct FlushOnExit {FlushOnExit()=default;FlushOnExit(const FlushOnExit&)=delete;~FlushOnExit(){flush();}};
inline void install(){sevk_jobs::handoff_hook=&flush;}
}
