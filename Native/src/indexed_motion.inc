void init_indexed_motion(uint32_t kind,const void* vertex,uint64_t vertex_bytes,const void* pixel,uint64_t pixel_bytes){
    init_indexed_attachment(0,3,kind,vertex,vertex_bytes,pixel,pixel_bytes,true);
}
void invalidate_indexed_motion_history(){
    // The explicit scene-clear caller has waited for all submitted work.
    indexed_motion.actors.clear();indexed_motion.previous_actors.clear();indexed_motion.family_epoch=UINT64_MAX;indexed_motion.sources.reset();indexed_motion.frame=UINT64_MAX;indexed_motion.source_epoch=UINT64_MAX;
    for(uint32_t slot=0;slot<2;++slot){indexed_motion.uploaded_sources[slot].reset();destroy_buffer(indexed_motion.previous_rows[slot]);destroy_buffer(indexed_motion.previous_sources[slot]);}
    auto& g=indexed_motion.gpu;g.frame=UINT64_MAX;g.ready=false;g.count[0]=g.count[1]=0;g.families_epoch[0]=g.families_epoch[1]=UINT64_MAX;
}
// Actor history for the indexed motion replay. By default the GPU builds it (dispatch_indexed_motion
// below). With SE_VULKAN_MOTION_GPU_HISTORY=0 the CPU does: start_indexed_motion hands the per-actor
// pass (about 8,000 actors, 0.35-0.5 ms of cache misses on Pertam) to job workers during GBuffer
// recording and prepare_indexed_motion joins it at the replay. Publication waits for recording to end,
// so the actor tables stay fixed meanwhile. SE_VULKAN_MOTION_ASYNC=0 runs that pass at the replay.
struct IndexedMotionHeader {float rows[12];uint32_t source_first,source_count,valid;float fade;};
static_assert(sizeof(IndexedMotionHeader)==64);
static constexpr uint32_t kMotionChunks=4;
struct MotionPending {uint64_t frame=UINT64_MAX;bool started{},ok{};uint32_t n{},main_view{};bool main_live{};float faded{};
    std::shared_ptr<const std::vector<uint8_t>> previous_sources;std::array<std::vector<uint32_t>,kMotionChunks> moved;} motion_pending;
sevk_jobs::Group motion_job;
const bool motion_async=env_flag("SE_VULKAN_MOTION_ASYNC",true);
// Writes this frame's actor and last frame's header for actor i.
void indexed_motion_write(uint32_t i,const IndexedMotionState::Actor* prior){
    const auto& r=opaque_reference;auto& state=indexed_motion;const auto& m=motion_pending;const auto& a=r.rec_actors[i];auto& current=state.actors[i];
    current.key=(uint64_t(a.owner)<<32)|a.generation;
    for(uint32_t row=0;row<3;++row){for(uint32_t column=0;column<3;++column)current.rows[row*4+column]=a.basis[row*3+column];current.rows[row*4+3]=float(a.translation[row]-r.frame.camera[row]);}
    current.source_first=a.source_first;current.source_count=a.source_count;const bool known=a.family<state.family_type.size();current.type=known?state.family_type[a.family]:UINT32_MAX;current.fade=known&&state.family_fade[a.family]?m.faded:0.f;
    current.active=(a.flags&1)&&m.main_live&&!(a.hidden_views[m.main_view/32]&(1u<<(m.main_view%32)));
    IndexedMotionHeader output{};
    if(prior&&prior->active&&prior->type==current.type&&prior->source_count==current.source_count){std::memcpy(output.rows,prior->rows.data(),48);output.source_first=prior->source_first;output.source_count=prior->source_count;output.fade=prior->fade;output.valid=1;
        if(m.previous_sources && (uint64_t(prior->source_first)+prior->source_count)*64<=m.previous_sources->size())output.valid|=2;}
    std::memcpy(static_cast<IndexedMotionHeader*>(state.previous_rows[slot_index].mapped)+i,&output,sizeof(output));
}
// An actor normally sits at the same index as last frame; one that moved (a republication) is
// resolved after the join through a map.
void indexed_motion_range(uint32_t k){
    const auto& r=opaque_reference;const auto& previous=indexed_motion.previous_actors;auto& m=motion_pending;auto& moved=m.moved[k];moved.clear();
    for(uint32_t i=uint32_t(uint64_t(m.n)*k/kMotionChunks),e=uint32_t(uint64_t(m.n)*(k+1)/kMotionChunks);i<e;++i){
        const auto& a=r.rec_actors[i];uint64_t key=(uint64_t(a.owner)<<32)|a.generation;
        if(i<previous.size()&&previous[i].key==key)indexed_motion_write(i,&previous[i]);else if(previous.empty())indexed_motion_write(i,nullptr);else moved.push_back(i);}
}
void join_indexed_motion() noexcept {if(motion_pending.started){motion_job.join();motion_pending.started=false;}}
bool start_indexed_motion(WorldSlot& world_slot,bool async){
    MotionUs timer{this,"motion start us"};join_indexed_motion();
    // A pass the replay never finished left moved actors unwritten; its actors are no history.
    auto& m=motion_pending;const bool unfinished=m.ok;m.frame=stats.submitted_frames;m.ok=false;
    // Every entry of state.actors is overwritten by the pass, so it is resized, never cleared (zeroing 8,000 entries cost about 50 us).
    auto& state=indexed_motion;std::swap(state.actors,state.previous_actors);auto& previous=state.previous_actors;m.previous_sources=state.sources;
    if(unfinished || state.frame==UINT64_MAX || state.frame+1!=stats.submitted_frames)previous.clear();state.frame=stats.submitted_frames;
    auto& r=opaque_reference;
    if(!state.pipelines[0] || !opaque_stock.ready || !r.frame_ready || r.rec_actors.empty()){state.actors.clear();return false;}
    record_count("motion indexed actors",double(r.rec_actors.size()));
    if(!state.sources || state.source_epoch!=opaque_source_epoch){record_count("motion source snapshots",1);record_count("motion source bytes",double(r.source_inputs.size()));state.sources=std::make_shared<const std::vector<uint8_t>>(r.source_inputs);state.source_epoch=opaque_source_epoch;}
    if(previous.empty())m.previous_sources.reset();
    refresh_indexed_motion_families();
    m.main_view=gpu_resident.published?gpu_resident.view_map[0]:0;
    m.main_live=m.main_view<r.view_count&&(r.views[m.main_view].flags&1);m.faded=motion_distance_fade(world_slot,2560);
    m.n=uint32_t(r.rec_actors.size());state.actors.resize(m.n);
    world_buffer(state.previous_rows[slot_index],uint64_t(m.n)*sizeof(IndexedMotionHeader),VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);
    m.ok=true;m.started=true;
    if(async)for(uint32_t k=0;k<kMotionChunks;++k)sevk_jobs::shared().submit(motion_job,sevk_jobs::Upload,sevk_jobs::Priority::Normal,[this,k]{indexed_motion_range(k);});
    else if(parallel_prepare&&m.n>=1024)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,kMotionChunks,kMotionChunks,[this](uint32_t k){indexed_motion_range(k);});
    else for(uint32_t k=0;k<kMotionChunks;++k)indexed_motion_range(k);
    return true;
}
// Families, parts and batches change only with the GPU scene; classifying them every frame walked
// every part (about 36,000 in the Pertam flight, 0.7 ms). Returns true when rebuilt.
bool refresh_indexed_motion_families(){
    auto& state=indexed_motion;auto& r=opaque_reference;auto& family_type=state.family_type;auto& family_fade=state.family_fade;
    if(state.family_epoch==opaque_family_epoch&&family_type.size()==r.family_inputs.size()&&state.family_parts==r.part_inputs.size()&&state.family_batches==opaque_stock.batches.size())return false;
    record_count("motion family rebuilds",1);
    family_type.assign(r.family_inputs.size(),UINT32_MAX);family_fade.assign(r.family_inputs.size(),0);
    for(uint32_t family=0;family<r.family_inputs.size();++family){const auto& f=r.family_inputs[family];for(uint32_t p=f.first_part;p<f.first_part+f.part_count;++p){const auto& part=r.part_inputs[p];if(!(part.flags&2))continue;const auto& batch=opaque_stock.batches.at(part.reserved).input;
        if(family_type[family]==UINT32_MAX)family_type[family]=batch.old?world.pipelines.at(batch.main_pipeline).type:5u;family_fade[family]=family_fade[family]||(batch.old&&batch.main_pipeline>=2560);
    }}
    state.family_epoch=opaque_family_epoch;state.family_parts=r.part_inputs.size();state.family_batches=opaque_stock.batches.size();++state.gpu.family_revision;return true;
}
// GPU-built actor history (SE_VULKAN_MOTION_GPU_HISTORY, default on): gpu_opaque_reference_motion_cs
// derives each actor's rows from the slot's actor buffer the GPU scene already uploads, matches it to
// last frame's history by index or key hash, and writes the same 64 B headers the CPU path writes.
// The render thread does no per-actor work; history buffers are GPU-only and queue-ordered.
const bool motion_gpu_history=env_flag("SE_VULKAN_MOTION_GPU_HISTORY",true);
struct MotionHistoryControl {uint32_t count,previous_count,has_history,main_view,main_live,family_count,previous_source_units,previous_mask,next_mask;float faded;uint32_t camera[6];};
static_assert(sizeof(MotionHistoryControl)==64);
static_assert(sizeof(SevkOpaqueActor)==320&&offsetof(SevkOpaqueActor,basis)==216&&offsetof(SevkOpaqueActor,owner)==272&&offsetof(SevkOpaqueActor,source_first)==288&&offsetof(SevkOpaqueActor,hidden_views)==308,"gpu_opaque_reference_motion_cs reads SevkOpaqueActor at these offsets");
void ensure_motion_history_pipeline(){
    auto& g=indexed_motion.gpu;if(g.pipeline)return;
    VkDescriptorSetLayoutBinding bindings[7]{};for(uint32_t i=0;i<7;++i)bindings[i]={i,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,1,VK_SHADER_STAGE_COMPUTE_BIT,nullptr};
    VkDescriptorSetLayoutCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};info.bindingCount=7;info.pBindings=bindings;
    VkShaderModule shader{};
    try{if(!g.layout)check(vkCreateDescriptorSetLayout(device,&info,nullptr,&g.layout),"motion history descriptors");
        if(!g.pipeline_layout){VkPushConstantRange push{VK_SHADER_STAGE_COMPUTE_BIT,0,sizeof(MotionHistoryControl)};VkPipelineLayoutCreateInfo layout{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};layout.setLayoutCount=1;layout.pSetLayouts=&g.layout;layout.pushConstantRangeCount=1;layout.pPushConstantRanges=&push;check(vkCreatePipelineLayout(device,&layout,nullptr,&g.pipeline_layout),"motion history pipeline layout");}
        shader=opaque_reference_shader("gpu_opaque_reference_motion_cs");
        VkComputePipelineCreateInfo create{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};create.stage={VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,nullptr,0,VK_SHADER_STAGE_COMPUTE_BIT,shader,"main",nullptr};create.layout=g.pipeline_layout;
        check(vkCreateComputePipelines(device,pipeline_cache,1,&create,nullptr,&g.pipeline),"motion history pipeline");vkDestroyShaderModule(device,shader,nullptr);
    }catch(...){if(shader)vkDestroyShaderModule(device,shader,nullptr);throw;}
}
// Grows a GPU-only buffer that an earlier frame may still read: the old one is released once this recording completes.
void motion_history_buffer(Buffer& buffer,uint64_t bytes,VkBufferUsageFlags usage){
    if(buffer.handle&&buffer.bytes>=bytes)return;auto& g=indexed_motion.gpu;
    if(buffer.handle)g.retired.emplace_back(next_completion,buffer);
    buffer=make_buffer(std::max<uint64_t>(bytes+bytes/2,4096),usage,false);
}
bool dispatch_indexed_motion(VkCommandBuffer cmd,WorldSlot& world_slot){
    auto& state=indexed_motion;auto& g=state.gpu;auto& r=opaque_reference;
    if(g.frame==stats.submitted_frames)return g.ready; // GPU velocity owners already dispatched this frame
    MotionUs timer{this,"motion start us"};
    for(auto it=g.retired.begin();it!=g.retired.end();)if(it->first<=stats.completed_timeline){destroy_buffer(it->second);it=g.retired.erase(it);}else ++it;
    const bool consecutive=g.frame!=UINT64_MAX&&g.frame+1==stats.submitted_frames&&g.ready;
    g.ready=false;
    auto& slot=r.slots[slot_index];
    if(!state.pipelines[0] || !opaque_stock.ready || !r.frame_ready || r.rec_actors.empty() || !slot.actors.handle){g.frame=UINT64_MAX;return false;}
    g.frame=stats.submitted_frames;
    const uint32_t n=uint32_t(std::min<uint64_t>(r.rec_actors.size(),slot.actors.bytes/sizeof(SevkOpaqueActor)));
    record_count("motion indexed actors",double(n));
    ensure_motion_history_pipeline();
    // Last frame's sources pair with last frame's history.
    std::shared_ptr<const std::vector<uint8_t>> previous_sources=consecutive?state.sources:nullptr;
    if(!state.sources || state.source_epoch!=opaque_source_epoch){record_count("motion source snapshots",1);record_count("motion source bytes",double(r.source_inputs.size()));state.sources=std::make_shared<const std::vector<uint8_t>>(r.source_inputs);state.source_epoch=opaque_source_epoch;}
    refresh_indexed_motion_families();
    auto& families=g.families[slot_index];const uint32_t family_count=uint32_t(state.family_type.size());
    if(g.families_epoch[slot_index]!=g.family_revision || !families.handle){
        world_buffer(families,std::max<uint64_t>(uint64_t(family_count)*8,64),VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);auto* words=static_cast<uint32_t*>(families.mapped);
        for(uint32_t f=0;f<family_count;++f){words[f*2]=state.family_type[f];words[f*2+1]=state.family_fade[f];}
        check(vmaFlushAllocation(allocator,families.memory,0,VK_WHOLE_SIZE),"flush motion history families");g.families_epoch[slot_index]=g.family_revision;}
    const uint32_t main_view=gpu_resident.published?gpu_resident.view_map[0]:0;const bool main_live=main_view<r.view_count&&(r.views[main_view].flags&1);
    const uint32_t previous=g.written,next=g.written^1u;uint32_t mask=1023;while(mask+1<2ull*n)mask=mask*2+1;
    const VkBufferUsageFlags storage=VK_BUFFER_USAGE_STORAGE_BUFFER_BIT,cleared=VK_BUFFER_USAGE_STORAGE_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    if(!g.history[previous].handle){motion_history_buffer(g.history[previous],uint64_t(n)*80,storage);motion_history_buffer(g.hash[previous],uint64_t(mask+1)*4,cleared);g.count[previous]=0;}
    motion_history_buffer(g.history[next],uint64_t(n)*80,storage);motion_history_buffer(g.hash[next],uint64_t(mask+1)*4,cleared);
    // Headers belong to this slot, which begin_frame has waited.
    auto& headers=state.previous_rows[slot_index];const uint64_t header_bytes=std::max<uint64_t>(uint64_t(n)*sizeof(IndexedMotionHeader),64);
    if(!headers.handle||headers.bytes<header_bytes||headers.mapped){destroy_buffer(headers);headers=make_buffer(std::max<uint64_t>(header_bytes+header_bytes/2,4096),storage,false);}
    const bool history=consecutive&&g.count[previous]>0;
    MotionHistoryControl control{n,history?g.count[previous]:0u,(history?1u:0u)|(previous_sources?2u:0u),main_view,main_live?1u:0u,family_count,previous_sources?uint32_t(previous_sources->size()/64):0u,g.mask[previous],mask,motion_distance_fade(world_slot,2560),{}};
    std::memcpy(control.camera,r.frame.camera,24);
    auto set=world_set(world_slot,g.layout);
    Buffer* buffers[7]{&slot.actors,&families,&g.history[previous],&g.hash[previous],&g.history[next],&g.hash[next],&headers};VkDescriptorBufferInfo infos[7]{};VkWriteDescriptorSet writes[7]{};
    for(uint32_t i=0;i<7;++i){infos[i]={buffers[i]->handle,0,VK_WHOLE_SIZE};writes[i]={VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[i].dstSet=set;writes[i].dstBinding=i;writes[i].descriptorCount=1;writes[i].descriptorType=VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;writes[i].pBufferInfo=&infos[i];}
    vkUpdateDescriptorSets(device,7,writes,0,nullptr);
    // Last frame's dispatch wrote history[previous] and read history/hash[next].
    opaque_reference_dependency(cmd,VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT|VK_ACCESS_2_SHADER_STORAGE_READ_BIT,VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT|VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_SHADER_STORAGE_READ_BIT|VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT|VK_ACCESS_2_TRANSFER_WRITE_BIT);
    vkCmdFillBuffer(cmd,g.hash[next].handle,0,uint64_t(mask+1)*4,0);
    opaque_reference_dependency(cmd,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,VK_ACCESS_2_SHADER_STORAGE_READ_BIT|VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT);
    vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,g.pipeline);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,g.pipeline_layout,0,1,&set,0,nullptr);
    vkCmdPushConstants(cmd,g.pipeline_layout,VK_SHADER_STAGE_COMPUTE_BIT,0,sizeof(control),&control);vkCmdDispatch(cmd,(n+63)/64,1,1);
    opaque_reference_dependency(cmd,VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_STORAGE_READ_BIT);
    g.count[next]=n;g.mask[next]=mask;g.written=next;g.ready=true;
    upload_indexed_motion_inputs(previous_sources);
    return true;
}
// Called once per frame by the replay (or by GPU velocity owners before the GBuffer).
void begin_indexed_motion(WorldSlot& slot){
    if(!motion_gpu_history&&motion_async&&parallel_prepare)start_indexed_motion(slot,true);
}
bool prepare_indexed_motion(VkCommandBuffer cmd,WorldSlot& world_slot){
    if(motion_gpu_history)return dispatch_indexed_motion(cmd,world_slot);
    auto& m=motion_pending;
    if(m.frame!=stats.submitted_frames){join_indexed_motion();start_indexed_motion(world_slot,false);}
    if(!m.ok){join_indexed_motion();return false;}
    if(m.started){motion_job.wait();m.started=false;}
    auto& state=indexed_motion;auto& r=opaque_reference;const auto& previous=state.previous_actors;
    bool moved_any=false;for(const auto& list:m.moved)moved_any|=!list.empty();
    if(moved_any){record_count("motion moved maps",1);state.moved.clear();state.moved.reserve(previous.size());for(uint32_t p=0;p<previous.size();++p)state.moved.emplace(previous[p].key,p);
        for(const auto& list:m.moved)for(uint32_t i:list){const auto& a=r.rec_actors[i];auto found=state.moved.find((uint64_t(a.owner)<<32)|a.generation);indexed_motion_write(i,found==state.moved.end()?nullptr:&previous[found->second]);}}
    m.ok=false;// one replay per start
    check(vmaFlushAllocation(allocator,state.previous_rows[slot_index].memory,0,VK_WHOLE_SIZE),"flush current-slot indexed actor history");
    upload_indexed_motion_inputs(m.previous_sources);return true;
}
// Uploads last frame's source snapshot when it changed and binds the replay's inputs for this slot.
void upload_indexed_motion_inputs(const std::shared_ptr<const std::vector<uint8_t>>& previous_sources){
    auto& state=indexed_motion;auto& r=opaque_reference;
    uint64_t bytes=previous_sources?previous_sources->size():0,needed=std::max(uint64_t(64),bytes);bool source_dirty=state.uploaded_sources[slot_index]!=previous_sources || !state.previous_sources[slot_index].handle || state.previous_sources[slot_index].bytes<needed;
    if(source_dirty){record_count("motion source uploads",1);world_buffer(state.previous_sources[slot_index],needed,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);
        if(bytes)std::memcpy(state.previous_sources[slot_index].mapped,previous_sources->data(),size_t(bytes));else std::memset(state.previous_sources[slot_index].mapped,0,64);
        check(vmaFlushAllocation(allocator,state.previous_sources[slot_index].memory,0,VK_WHOLE_SIZE),"flush changed indexed motion source snapshot");state.uploaded_sources[slot_index]=previous_sources;
    }
    auto& slot=r.slots[slot_index];Buffer* buffers[]{&slot.stock_colour,&slot.stock_objects,&r.sources,&slot.stock_draws,&slot.references,&state.previous_rows[slot_index],&state.previous_sources[slot_index]};VkDescriptorBufferInfo infos[7]{};VkWriteDescriptorSet writes[7]{};
    for(uint32_t i=0;i<7;++i){infos[i]={buffers[i]->handle,0,buffers[i]->bytes};writes[i]={VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[i].dstSet=world.motion_indexed_sets[slot_index];writes[i].dstBinding=128+i;writes[i].descriptorCount=1;writes[i].descriptorType=VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;writes[i].pBufferInfo=&infos[i];}vkUpdateDescriptorSets(device,7,writes,0,nullptr);
}
void record_indexed_motion(VkCommandBuffer cmd,WorldSlot& slot){
    auto& r=opaque_reference;uint32_t view=gpu_resident.published?gpu_resident.view_map[0]:0;if(view>=r.view_count || !(r.views[view].flags&1) || (r.views[view].flags&34))return;
    VkDescriptorSet sets[]{world.motion_sets[slot_index],world.motion_indexed_sets[slot_index]};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.attach_indexed_layout,0,2,sets,0,nullptr);
    // Command-buffer-local state, like the classic motion replay. No cache
    // survives this scope or borrows state from another frame/recording worker.
    static const bool cache=env_flag("SE_VULKAN_MOTION_BIND_CACHE",true);
    VkPipeline bound_pipeline{};VkBuffer bound_vertices{},bound_indices{};WorldRasterCache raster{};
    uint32_t draws=0,bindings=0;
    uint32_t count=r.view_batches?uint32_t(r.recording_batches.at(view).size()):uint32_t(opaque_stock.batches.size());
    for(uint32_t n=0;n<count;++n){uint32_t b=r.view_batches?r.recording_batches[view][n]:n;const auto& batch=opaque_stock.batches[b];const auto& input=batch.input;const auto range=r.ranges[b];if(!range.capacity)continue;
        if(gbuffer_velocity.frame&&(input.old?opaque_stock.older[input.main_pipeline].velocity:opaque_stock.newer[input.main_pipeline].velocity))continue;
        uint32_t type=input.old?world.pipelines.at(input.main_pipeline).type:0,kind=input.old?(type==0?0u:type>=2&&type<=4?type-1:UINT32_MAX):4u;if(kind>4||!indexed_motion.pipelines[kind])throw std::runtime_error("indexed motion geometry class unavailable");
        if(!cache||bound_pipeline!=indexed_motion.pipelines[kind]){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,indexed_motion.pipelines[kind]);bound_pipeline=indexed_motion.pipelines[kind];++bindings;}
        world_model_raster(cmd,input.main_pipeline,(input.flags&1)?0x10000000u:0x08000000u,false,VK_CULL_MODE_NONE,false,cache?&raster:nullptr);
        VkDeviceSize zero=0;
        if(!cache||bound_vertices!=batch.vertices){vkCmdBindVertexBuffers(cmd,0,1,&batch.vertices,&zero);bound_vertices=batch.vertices;++bindings;}
        if(!cache||bound_indices!=batch.indices){vkCmdBindIndexBuffer(cmd,batch.indices,0,VK_INDEX_TYPE_UINT32);bound_indices=batch.indices;++bindings;}
        struct Push {uint32_t base;float fade,width,height;} push{view*r.draw_capacity+range.first,input.old?motion_distance_fade(slot,input.main_pipeline):0.f,float(extent.width),float(extent.height)};
        vkCmdPushConstants(cmd,world.attach_indexed_layout,VK_SHADER_STAGE_VERTEX_BIT,0,sizeof(push),&push);vkCmdDrawIndexedIndirectCount(cmd,r.slots[slot_index].args.handle,uint64_t(push.base)*sizeof(SevkOpaqueIndirect),r.slots[slot_index].counts.handle,(b*r.view_count+view)*4,range.capacity,sizeof(SevkOpaqueIndirect));++draws;
    }
    record_count("indexed motion draws",double(draws));record_count("indexed motion bindings",double(bindings));
}
void cleanup_indexed_motion() noexcept {
    join_indexed_motion();
    for(auto& pipeline:indexed_motion.pipelines)if(pipeline)vkDestroyPipeline(device,pipeline,nullptr);
    for(auto& buffer:indexed_motion.previous_rows)destroy_buffer(buffer);for(auto& buffer:indexed_motion.previous_sources)destroy_buffer(buffer);
    auto& g=indexed_motion.gpu;for(auto* buffers:{g.history,g.hash,g.families})for(uint32_t i=0;i<2;++i)destroy_buffer(buffers[i]);for(auto& retired:g.retired)destroy_buffer(retired.second);
    if(g.pipeline)vkDestroyPipeline(device,g.pipeline,nullptr);if(g.pipeline_layout)vkDestroyPipelineLayout(device,g.pipeline_layout,nullptr);if(g.layout)vkDestroyDescriptorSetLayout(device,g.layout,nullptr);
    indexed_motion={};
}
