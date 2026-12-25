void particle_dependency(VkCommandBuffer cmd){VkMemoryBarrier2 b{VK_STRUCTURE_TYPE_MEMORY_BARRIER_2};b.srcStageMask=b.dstStageMask=VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;b.srcAccessMask=VK_ACCESS_2_MEMORY_READ_BIT|VK_ACCESS_2_MEMORY_WRITE_BIT;b.dstAccessMask=VK_ACCESS_2_MEMORY_READ_BIT|VK_ACCESS_2_MEMORY_WRITE_BIT;VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.memoryBarrierCount=1;d.pMemoryBarriers=&b;vkCmdPipelineBarrier2(cmd,&d);}
void init_particles(uint32_t id,const void* data,uint64_t bytes){
    if(recording || id>=10)throw std::runtime_error("invalid particle stage/state");wait(next_completion);init_world_layouts();auto& p=particles.stages[id];if(p.module)throw std::runtime_error("particle stage already initialized");
    SpvReflectShaderModule reflection{};VkShaderModule module{};
    try{module=world_shader(data,bytes,id<8?VK_SHADER_STAGE_COMPUTE_BIT:id==8?VK_SHADER_STAGE_VERTEX_BIT:VK_SHADER_STAGE_FRAGMENT_BIT,reflection);
        std::vector<VkDescriptorSetLayoutBinding> bindings;
        for(uint32_t i=0;i<reflection.descriptor_binding_count;++i){auto& b=reflection.descriptor_bindings[i];uint32_t logical=b.binding%1024;if(b.set || b.count!=1 || (id==8?b.binding<1024:b.binding>=1024))throw std::runtime_error("particle register relocation/set changed");auto type=static_cast<VkDescriptorType>(b.descriptor_type);
            bool uniform=type==VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER&&((logical==0&&b.block.size==1280)||(logical==1&&b.block.size==16)||(logical==4&&b.block.size==1200));
            bool storage=type==VK_DESCRIPTOR_TYPE_STORAGE_BUFFER && (logical==128||logical==129||logical==130||logical==384||logical==385||logical==387||logical==388||(logical>=513&&logical<=516));
            bool texel=type==VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER && (logical==386||logical==387);
            bool image=type==VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE && (logical==128||logical==129||logical==130||logical==139||logical==144)&&!b.image.ms&&b.image.dim==(logical==139?SpvDimCube:SpvDim2D)&&b.image.arrayed==(logical==144||(id==9&&logical==129));
            bool sampler=type==VK_DESCRIPTOR_TYPE_SAMPLER && (logical==256||logical==258||logical==259||logical==271);
            if(!(uniform||storage||texel||image||sampler))throw std::runtime_error("unsupported particle descriptor "+std::to_string(b.binding));bindings.push_back({b.binding,type,1,VkShaderStageFlags(id<8?VK_SHADER_STAGE_COMPUTE_BIT:id==8?VK_SHADER_STAGE_VERTEX_BIT:VK_SHADER_STAGE_FRAGMENT_BIT),nullptr});p.bindings.emplace_back(b.binding,type);
        }
        if(reflection.push_constant_block_count)throw std::runtime_error("particle push constants unsupported");
        if(id==9){if(!particles.stages[8].module)throw std::runtime_error("particle vertex stage must precede pixel");for(auto [b,t]:particles.stages[8].bindings)bindings.push_back({b,t,1,VK_SHADER_STAGE_VERTEX_BIT,nullptr});p.bindings.insert(p.bindings.end(),particles.stages[8].bindings.begin(),particles.stages[8].bindings.end());}
        VkDescriptorSetLayoutCreateInfo l{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};l.bindingCount=uint32_t(bindings.size());l.pBindings=bindings.data();check(vkCreateDescriptorSetLayout(device,&l,nullptr,&p.layout),"particle stage descriptors");p.pipeline_layout=world_pipeline_layout(p.layout);
        if(id<8){VkComputePipelineCreateInfo c{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};c.stage={VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,nullptr,0,VK_SHADER_STAGE_COMPUTE_BIT,module,"__compute_shader",nullptr};c.layout=p.pipeline_layout;check(vkCreateComputePipelines(device,pipeline_cache,1,&c,nullptr,&p.pipeline),"stock particle compute");}
        else if(id==9){VkFormat formats[]{VK_FORMAT_R16G16B16A16_SFLOAT,VK_FORMAT_R16_SFLOAT};p.pipeline=world_graphics(particles.stages[8].module,"__vertex_shader",module,"__pixel_shader",p.pipeline_layout,{},{},formats,2,true,false,false,false,3,true);}
        p.module=module;spvReflectDestroyShaderModule(&reflection);
    }catch(...){p.bindings.clear();if(reflection._internal)spvReflectDestroyShaderModule(&reflection);if(module)vkDestroyShaderModule(device,module,nullptr);throw;}
}
// Buffers sized by the particle capacity (render_limits.h). A capacity change retires them; the next
// prepare_particles makes them again and reruns InitDeadList, so live particles are dropped once.
void particle_capacity_buffers(){
    if(particles.particle.handle)return;const uint32_t capacity=particles.capacity;
    const VkBufferUsageFlags usage=VK_BUFFER_USAGE_STORAGE_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_SRC_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    // Stock InitDeadList appends 1..capacity. Index zero is its exhaustion sentinel.
    particles.particle=make_buffer(uint64_t(capacity+1)*64,usage,false);particles.dead=make_buffer(uint64_t(capacity)*4,usage,false);for(auto& b:particles.alive)b=make_buffer(uint64_t(capacity)*4,usage,false);
    particles.indices=make_buffer(uint64_t(capacity)*24,VK_BUFFER_USAGE_INDEX_BUFFER_BIT,true);auto* index=static_cast<uint32_t*>(particles.indices.mapped);for(uint32_t i=0;i<capacity;++i){uint32_t base=i*4;uint32_t quad[]{base,base+1,base+2,base+2,base+1,base+3};std::memcpy(index+i*6,quad,24);}check(vmaFlushAllocation(allocator,particles.indices.memory,0,VK_WHOLE_SIZE),"particle index stream");
    particles.initialized=false;particles.stats.dead=capacity;
}
void retire_buffer(Buffer& buffer){if(buffer.handle){Mesh holder{};holder.vertices=buffer;retired.push_back({next_completion,{},holder});buffer={};}}
void set_particle_capacity(uint32_t capacity){
    if(capacity==particles.capacity)return;particles.capacity=capacity;
    for(auto* b:{&particles.particle,&particles.dead,&particles.alive[0],&particles.alive[1],&particles.indices})retire_buffer(*b);
    particles.initialized=false;particles.readback_valid[0]=particles.readback_valid[1]=false;
}
void particle_buffers(){
    particle_capacity_buffers();if(particles.counters[0].handle)return;
    const VkBufferUsageFlags usage=VK_BUFFER_USAGE_STORAGE_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_SRC_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT;
    for(auto& b:particles.counters)b=make_buffer(4,usage,false);
    particles.draw_args=make_buffer(20,usage|VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT|VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT,false);particles.sim_args=make_buffer(16,usage|VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT|VK_BUFFER_USAGE_STORAGE_TEXEL_BUFFER_BIT,false);particles.active=make_buffer(16,usage|VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT,false);
    VkBufferViewCreateInfo v{VK_STRUCTURE_TYPE_BUFFER_VIEW_CREATE_INFO};v.format=VK_FORMAT_R32_UINT;v.range=VK_WHOLE_SIZE;v.buffer=particles.draw_args.handle;check(vkCreateBufferView(device,&v,nullptr,&particles.draw_view),"particle draw args view");v.buffer=particles.sim_args.handle;check(vkCreateBufferView(device,&v,nullptr,&particles.sim_view),"particle simulation args view");
    for(uint32_t i=0;i<2;++i){particles.emitters[i]=make_buffer(1024*464,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT,true);particles.emit_constants[i]=make_buffer(16,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT,true);particles.readback[i]=make_buffer(16,VK_BUFFER_USAGE_TRANSFER_DST_BIT,true);}
}
VkDescriptorSet particle_set(WorldSlot& slot,uint32_t stage,bool drawing=false){
    auto& p=particles.stages[stage];auto& generation=post.particles[stage];auto set=world_set(slot,p.layout);
    for(auto [binding,type]:(generation.generation?generation.bindings:p.bindings)){uint32_t b=binding%1024;
        auto catalog=std::find_if(generation.catalog.begin(),generation.catalog.end(),[&](auto r){return r.binding==binding;});if(catalog!=generation.catalog.end()){write_stage_catalog(set,1536+stage,*catalog);continue;}
        if(type==VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER&&b==6){write_stage_extras(set,1536+stage,binding);continue;}
        if(type==VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER){Buffer* buffer=b==0?&slot.frame:b==4?&transparency.shadow_constants[slot_index]:drawing?&particles.active:&particles.emit_constants[slot_index];world_write_buffer(set,binding,*buffer,b==0?1280:b==4?1200:16,type);}
        else if(type==VK_DESCRIPTOR_TYPE_STORAGE_BUFFER){Buffer* buffer=nullptr;switch(b){case 128:case 384:buffer=&particles.particle;break;case 129:buffer=&particles.emitters[slot_index];break;case 130:buffer=&particles.alive[drawing?particles.index:1-particles.index];break;case 385:buffer=&particles.dead;break;case 387:case 388:buffer=&particles.alive[b-387];break;default:if(b>=513&&b<=516)buffer=&particles.counters[b-513];}if(!buffer)throw std::runtime_error("particle buffer contract mismatch");world_write_buffer(set,binding,*buffer,buffer->bytes,type);}
        else if(type==VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER){VkBufferView view=b==386?particles.draw_view:particles.sim_view;VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=binding;w.descriptorCount=1;w.descriptorType=type;w.pTexelBufferView=&view;vkUpdateDescriptorSets(device,1,&w,0,nullptr);}
        else if(type==VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE){VkImageView view=b==128?world.gbuffer[3].view:b==130?world.gbuffer[1].view:b==139?(probes.ready?probes.final[0].image.view:world.ambient.view):b==144?transparency.csm.view:world.arrays.at(particles.atlas).view;VkDescriptorImageInfo image{{},view,drawing&&b==128?VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=binding;w.descriptorCount=1;w.descriptorType=type;w.pImageInfo=&image;vkUpdateDescriptorSets(device,1,&w,0,nullptr);}
        else if(type==VK_DESCRIPTOR_TYPE_SAMPLER)world_write_image(set,binding,{},environment_generation_sampler(b),true);
    }return set;
}
void particle_dispatch(VkCommandBuffer cmd,WorldSlot& slot,uint32_t stage,uint32_t x,uint32_t y=1,bool indirect=false){auto& p=particles.stages[stage];if(!p.pipeline)throw std::runtime_error("particle compute stage unavailable");auto set=particle_set(slot,stage);vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,p.pipeline);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,p.pipeline_layout,0,1,&set,0,nullptr);if(indirect)vkCmdDispatchIndirect(cmd,particles.sim_args.handle,0);else vkCmdDispatch(cmd,x,y,1);if(!indirect&&x&&y&&post.particles[stage].generation)post_note_execution(1536+stage);++particles.stats.dispatches;particle_dependency(cmd);}
// Indirect participation is resolved only after the corresponding submission completes.
void particle_resolve_generation_slot(uint32_t slot){
    if(!particles.generation_pending[slot])return;particles.generation_pending[slot]=false;check(vmaInvalidateAllocation(allocator,particles.readback[slot].memory,0,32),"particle generation completion readback");auto* values=static_cast<const uint32_t*>(particles.readback[slot].mapped);
    auto note=[&](uint32_t stage){auto& state=post.particles[stage];if(!state.generation||state.generation!=particles.generation_token[slot])return;++state.executions;if(particles.generation_completion[slot]>=state.last_completion){state.last_completion=particles.generation_completion[slot];state.last_frame=particles.generation_frame[slot];}};
    if(values[3]&&values[4]&&values[5])note(particles.generation_sim[slot]);if(particles.generation_draw[slot]&&values[0]&&values[6]){note(8);note(9);}
}
void particle_resolve_generations(uint64_t completed){for(uint32_t slot=0;slot<2;++slot)if(particles.generation_pending[slot]&&particles.generation_completion[slot]<=completed)particle_resolve_generation_slot(slot);}
void prepare_particles(VkCommandBuffer cmd,WorldSlot& slot){
    if(!particles.queued)return;particle_buffers();
    if(particles.readback_valid[slot_index]){particle_resolve_generation_slot(slot_index);check(vmaInvalidateAllocation(allocator,particles.readback[slot_index].memory,0,16),"particle completed readback");auto* values=static_cast<uint32_t*>(particles.readback[slot_index].mapped);particles.stats.indices=values[0];particles.stats.alive=values[1];particles.stats.dead=values[2];}
    if(post.particles[0].generation)world_buffer(particles.readback[slot_index],32,VK_BUFFER_USAGE_TRANSFER_DST_BIT);
    particle_dependency(cmd);
    if(!particles.initialized||particles.reset){for(auto& b:particles.counters)vkCmdFillBuffer(cmd,b.handle,0,VK_WHOLE_SIZE,0);for(auto& b:particles.alive)vkCmdFillBuffer(cmd,b.handle,0,VK_WHOLE_SIZE,0);vkCmdFillBuffer(cmd,particles.active.handle,0,VK_WHOLE_SIZE,0);particle_dependency(cmd);particle_dispatch(cmd,slot,1,particles.capacity/render_limits::particle_group);particle_dispatch(cmd,slot,0,particles.capacity/render_limits::particle_group);particles.initialized=true;particles.reset=false;particles.index=0;}
    auto& emitter=particles.emitters[slot_index];std::memset(emitter.mapped,0,1024*464);if(!particles.packet.empty())std::memcpy(emitter.mapped,particles.packet.data(),particles.packet.size());
    uint32_t max_emit=0;for(uint32_t i=0;i<particles.count;++i){uint32_t emit;std::memcpy(&emit,particles.packet.data()+i*464+232,4);max_emit=std::max(max_emit,emit);}if(max_emit>particles.capacity)throw std::runtime_error("particle emit count exceeds capacity");uint32_t groups=(max_emit+127)/128;uint32_t cb[]{particles.count,groups,0,0};std::memcpy(particles.emit_constants[slot_index].mapped,cb,16);for(auto* b:{&emitter,&particles.emit_constants[slot_index]})check(vmaFlushAllocation(allocator,b->memory,0,VK_WHOLE_SIZE),"flush emitter packets");
    uint32_t input=particles.index,output=1-input;vkCmdFillBuffer(cmd,particles.counters[1].handle,0,4,0);vkCmdFillBuffer(cmd,particles.counters[2+output].handle,0,4,0);particle_dependency(cmd);
    if(groups&&particles.count){particle_dispatch(cmd,slot,2+input,groups,(particles.count+7)/8);particle_dispatch(cmd,slot,4,1);}
    vkCmdFillBuffer(cmd,particles.sim_args.handle,4,12,1);VkBufferCopy count{0,0,4};vkCmdCopyBuffer(cmd,particles.counters[2+input].handle,particles.sim_args.handle,1,&count);particle_dependency(cmd);particle_dispatch(cmd,slot,7,1);particle_dispatch(cmd,slot,5+input,0,1,true);
    // DecrementCounter may underflow for rounded dispatch lanes. Restore the consumed list to zero.
    vkCmdFillBuffer(cmd,particles.counters[2+input].handle,0,4,0);vkCmdCopyBuffer(cmd,particles.counters[2+output].handle,particles.active.handle,1,&count);particle_dependency(cmd);
    VkBufferCopy copy{0,0,4};vkCmdCopyBuffer(cmd,particles.draw_args.handle,particles.readback[slot_index].handle,1,&copy);copy.dstOffset=4;vkCmdCopyBuffer(cmd,particles.counters[2+output].handle,particles.readback[slot_index].handle,1,&copy);copy.dstOffset=8;vkCmdCopyBuffer(cmd,particles.counters[0].handle,particles.readback[slot_index].handle,1,&copy);if(post.particles[0].generation){VkBufferCopy dispatch{0,12,12};vkCmdCopyBuffer(cmd,particles.sim_args.handle,particles.readback[slot_index].handle,1,&dispatch);VkBufferCopy instances{4,24,4};vkCmdCopyBuffer(cmd,particles.draw_args.handle,particles.readback[slot_index].handle,1,&instances);particles.generation_token[slot_index]=post.particles[0].generation;particles.generation_completion[slot_index]=next_completion+1;particles.generation_frame[slot_index]=guest.frame.frame_index;particles.generation_sim[slot_index]=5+input;particles.generation_pending[slot_index]=true;particles.generation_draw[slot_index]=false;}
    particle_dependency(cmd);particles.readback_valid[slot_index]=true;++particles.stats.frames;
    particles.index=output; if(!particles.count&&!particles.atlas){particles.queued=false;particles.stats.alive=particles.stats.indices=0;particles.stats.dead=particles.capacity;particles.readback_valid[0]=particles.readback_valid[1]=false;}
}
void render_particles(VkCommandBuffer cmd,WorldSlot& slot){if(!particles.queued||!particles.initialized||!particles.atlas||!world.arrays.count(particles.atlas))return;auto& p=particles.stages[9];if(!p.pipeline)throw std::runtime_error("particle render stage unavailable");auto set=particle_set(slot,9,true);vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,p.pipeline);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,p.pipeline_layout,0,1,&set,0,nullptr);vkCmdBindIndexBuffer(cmd,particles.indices.handle,0,VK_INDEX_TYPE_UINT32);vkCmdDrawIndexedIndirect(cmd,particles.draw_args.handle,0,1,20);if(post.particles[9].generation)particles.generation_draw[slot_index]=true;++particles.stats.draws;}
void cleanup_particles(){for(auto& p:particles.stages){if(p.pipeline)vkDestroyPipeline(device,p.pipeline,nullptr);if(p.pipeline_layout)vkDestroyPipelineLayout(device,p.pipeline_layout,nullptr);if(p.layout)vkDestroyDescriptorSetLayout(device,p.layout,nullptr);if(p.module)vkDestroyShaderModule(device,p.module,nullptr);}for(auto v:{particles.draw_view,particles.sim_view})if(v)vkDestroyBufferView(device,v,nullptr);for(auto* b:{&particles.particle,&particles.dead,&particles.alive[0],&particles.alive[1],&particles.draw_args,&particles.sim_args,&particles.active,&particles.indices})destroy_buffer(*b);for(auto& b:particles.counters)destroy_buffer(b);for(uint32_t i=0;i<2;++i){destroy_buffer(particles.emitters[i]);destroy_buffer(particles.emit_constants[i]);destroy_buffer(particles.readback[i]);}}

void readback_particle_buffer(const SevkParticleReadback& request){
    static_assert(sizeof(SevkParticleReadback)==40);
    if(recording||request.size!=sizeof(request)||request.abi_version!=SEVK_ABI_VERSION||request.reserved||request.kind>10||!request.data||!request.bytes||request.bytes>65536||(request.offset|request.bytes)&3u)throw std::runtime_error("particle readback packet contract mismatch");
    Buffer* sources[]{&particles.particle,&particles.dead,&particles.alive[0],&particles.alive[1],&particles.counters[0],&particles.counters[1],&particles.counters[2],&particles.counters[3],&particles.draw_args,&particles.sim_args,&particles.active};auto& source=*sources[request.kind];
    if(!source.handle||request.offset>source.bytes||request.bytes>source.bytes-request.offset)throw std::runtime_error("particle readback range mismatch");wait(next_completion);particle_resolve_generations(next_completion);Buffer staging{};
    try{staging=make_buffer(request.bytes,VK_BUFFER_USAGE_TRANSFER_DST_BIT,true);immediate([&](VkCommandBuffer cmd){particle_dependency(cmd);VkBufferCopy copy{request.offset,0,request.bytes};vkCmdCopyBuffer(cmd,source.handle,staging.handle,1,&copy);particle_dependency(cmd);});check(vmaInvalidateAllocation(allocator,staging.memory,0,request.bytes),"particle diagnostic readback");std::memcpy(request.data,staging.mapped,size_t(request.bytes));destroy_buffer(staging);}catch(...){destroy_buffer(staging);throw;}
}
