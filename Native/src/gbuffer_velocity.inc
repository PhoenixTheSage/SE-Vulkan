// DX11's GBuffer velocity contract for admitted classic owners. Anomaly relocates
// VS b6 (240 B), PS b7 (16 B) and VS t15/t16 into set 2 under ANOMALY_SPIRV; the
// owning GBuffer invocation writes Target3 into world.motion, which the replay
// pass then loads instead of clearing and skips for those draws.
// Every classic stream takes local_matrix from the object block, so DX11 gives it the per-draw
// currToPrev rows. Skinned classic draws also read t16: DX11 PackPrevBones uploads last frame's
// palette per proxy draw; here each skinned draw gets the previous slot's object_.bone_matrix
// copy (already remapped like the current palette) at its own dynamic offset in binding 129.
// Fade-bank variants share their base stream and blended decals write Target3 as RG replace.
// Voxel GBuffer owners (20, 21) are static: their per-draw currToPrev rows are DX11's camera-only voxel motion.
// DX11 developer probes (Settings/VelocityProbe): 1 TargetClear, 2 MrtWrite, 3 HistoryCoverage, 4 PassEndClear.
// They replace real motion while enabled. The mode reaches every owner through b0 AnomalyProbeMode; MrtWrite
// also sets the PS b1 (DX11 b7) payload, and Target3 clear values follow DX11's ClearTarget/ApplySchedulerEndProbe.
uint32_t gbuffer_velocity_probe{};
void write_velocity_probe_payload(){if(!gbuffer_velocity.probe.handle)return;const float value[4]{gbuffer_velocity_probe==2?8.f:0.f,0.f,gbuffer_velocity_probe==2?1.f:0.f,0.f};std::memset(gbuffer_velocity.probe.mapped,0,64);std::memcpy(gbuffer_velocity.probe.mapped,value,16);check(vmaFlushAllocation(allocator,gbuffer_velocity.probe.memory,0,64),"flush GBuffer velocity probe");}
void set_gbuffer_velocity_probe(uint32_t mode){if(recording||mode>4)throw std::runtime_error("invalid GBuffer velocity probe");if(mode==gbuffer_velocity_probe)return;wait(next_completion);gbuffer_velocity_probe=mode;write_velocity_probe_payload();}
VkClearValue motion_probe_clear(){VkClearValue value{};value.color.float32[0]=gbuffer_velocity_probe==1?8.f:gbuffer_velocity_probe==2?-8.f:0.f;return value;}
bool gbuffer_velocity_admitted(uint32_t id,bool decal,bool voxel){return gbuffer_velocity_supported&&(decal||world_unfade(id)<(voxel?22u:20u));}
void gbuffer_velocity_layouts(){
    if(gbuffer_velocity.pipeline_layout)return;init_world_layouts();
    VkDescriptorSetLayoutCreateInfo empty{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};check(vkCreateDescriptorSetLayout(device,&empty,nullptr,&gbuffer_velocity.empty),"create empty velocity set1 layout");
    const VkShaderStageFlags stages=VK_SHADER_STAGE_VERTEX_BIT|VK_SHADER_STAGE_FRAGMENT_BIT;
    VkDescriptorSetLayoutBinding bindings[]{{0,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC,1,stages,nullptr},{1,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,1,stages,nullptr},{128,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,1,stages,nullptr},{129,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC,1,stages,nullptr}};
    VkDescriptorSetLayoutCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};info.bindingCount=4;info.pBindings=bindings;check(vkCreateDescriptorSetLayout(device,&info,nullptr,&gbuffer_velocity.layout),"create GBuffer velocity layout");
    VkDescriptorSetLayout sets[]{world.material_layout,gbuffer_velocity.empty,gbuffer_velocity.layout};
    VkPipelineLayoutCreateInfo pipeline{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};pipeline.setLayoutCount=3;pipeline.pSetLayouts=sets;check(vkCreatePipelineLayout(device,&pipeline,nullptr,&gbuffer_velocity.pipeline_layout),"create GBuffer velocity pipeline layout");
    VkPhysicalDeviceProperties props{};vkGetPhysicalDeviceProperties(physical,&props);const uint32_t align=std::max<uint32_t>(1u,uint32_t(props.limits.minStorageBufferOffsetAlignment));
    gbuffer_velocity.palette_stride=(kSkinPaletteBytes+align-1)/align*align;
}
// Exact descriptor contract of the relocated Anomaly.hlsli velocity resources.
bool gbuffer_velocity_binding(const SpvReflectDescriptorBinding& b){
    if(b.set!=2||b.count!=1)return false;
    if(b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER)return (b.binding==0&&b.block.size==sizeof(GBufferVelocityConstants))||(b.binding==1&&b.block.size==16);
    return b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_BUFFER&&(b.binding==128||b.binding==129);
}
// Owner GBuffer outputs: Target3 velocity plus declared pack attachments at SV_Target4..6 (DX11 slots).
uint32_t gbuffer_owner_formats(const SpvReflectShaderModule& pr,bool admitted,bool& velocity,std::array<VkFormat,7>& formats){
    velocity=false;uint32_t extras=0;
    for(uint32_t i=0;i<pr.output_variable_count;++i){auto& o=*pr.output_variables[i];if(o.decoration_flags&SPV_REFLECT_DECORATION_BUILT_IN)continue;
        if(o.location==3)velocity=true;else if(o.location>=4&&o.location<7)extras|=1u<<(o.location-4);else if(o.location>3)throw std::runtime_error("GBuffer owner output exceeds Target6");}
    if((velocity||extras)&&!admitted)throw std::runtime_error("GBuffer owner writes Target3+ outside the admitted velocity contract");
    if(extras&&!velocity)throw std::runtime_error("GBuffer owner writes pack attachments without the velocity contract");
    formats={stock_formats[0],stock_formats[1],stock_formats[2],VK_FORMAT_R16G16_SFLOAT,VK_FORMAT_UNDEFINED,VK_FORMAT_UNDEFINED,VK_FORMAT_UNDEFINED};uint32_t count=velocity?4u:3u;
    for(uint32_t s=0;s<3;++s)if(extras&(1u<<s)){const auto& target=world.attach[s];if(!(target.live||target.declared))throw std::runtime_error("GBuffer owner writes an undeclared attachment slot");formats[4+s]=attach_vk_format(target.format);count=5+s;}
    return count;
}
void gbuffer_velocity_cleanup() noexcept {
    for(auto& buffer:gbuffer_velocity.constants)destroy_buffer(buffer);destroy_buffer(gbuffer_velocity.probe);destroy_buffer(gbuffer_velocity.prev_world);destroy_buffer(gbuffer_velocity.prev_bones);for(auto& buffer:gbuffer_velocity.palettes)destroy_buffer(buffer);
    if(gbuffer_velocity.pipeline_layout)vkDestroyPipelineLayout(device,gbuffer_velocity.pipeline_layout,nullptr);
    for(auto layout:{gbuffer_velocity.layout,gbuffer_velocity.empty})if(layout)vkDestroyDescriptorSetLayout(device,layout,nullptr);
    gbuffer_velocity={};
}
void ensure_motion_image(){
    if(world.motion.view && world.motion_w==extent.width && world.motion_h==extent.height)return;
    wait(next_completion);if(world.motion.view)destroy_image(world.motion);
    world.motion=make_image(extent.width,extent.height,VK_FORMAT_R16G16_SFLOAT,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
    world.motion_w=extent.width;world.motion_h=extent.height;world.motion_sampled=false;
}
uint64_t motion_signature(){
    uint64_t signature=14695981039346656037ull;auto mix=[&](uint64_t value){signature^=value;signature*=1099511628211ull;};
    mix(world.current().draws.size());for(const auto& draw:world.current().draws){mix(draw.packet.mesh);mix(draw.packet.pipeline);mix(draw.gpu_object_at);mix(draw.instance_at);mix(draw.packet.instance_count);}
    return signature;
}
// Same history rule as the replay pass: matching draw signature and a mapped previous slot.
bool motion_history(WorldSlot& slot,uint64_t signature){
    auto& previous=world.slots[(slot_index+1)%world.slots.size()];
    return world.motion_have_signature && signature==world.motion_signature && previous.objects.mapped && previous.projections.mapped && slot.projections.handle;
}
// Prepares this frame's set-2 resources and the fourth main GBuffer attachment.
bool gbuffer_velocity_begin(VkCommandBuffer cmd,WorldSlot& slot){
    gbuffer_velocity.frame=false;gbuffer_velocity.voxel_resident=false;gbuffer_velocity.cursor=gbuffer_velocity.palette_cursor=gbuffer_velocity.palette_capacity=0;gbuffer_velocity.indexed_prepared=gbuffer_velocity.indexed_ready=false;gbuffer_velocity.gpu_set={};
    // Positions are camera-relative; a history-less GPU instance keeps DX11's camera-only motion.
    bool gpu_frame=opaque_stock.ready&&opaque_reference.frame_ready;
    if(gpu_frame){for(uint32_t i=0;i<3;++i){gbuffer_velocity.camera_delta[i]=gbuffer_velocity.camera_valid?float(opaque_reference.frame.camera[i]-gbuffer_velocity.camera[i]):0.f;gbuffer_velocity.camera[i]=opaque_reference.frame.camera[i];}gbuffer_velocity.camera_valid=true;}
    bool live=false,gpu=false;for(const auto& pipeline:world.pipelines)live|=pipeline.velocity;
    if(gpu_frame){for(const auto& pipeline:opaque_stock.newer)gpu|=pipeline.velocity;for(const auto& pipeline:opaque_stock.older)gpu|=pipeline.velocity;}
    uint32_t cells=0;if(pass_ready_now()){const auto& groups=pass_groups();for(const auto& group:groups)if(group.key.view==0&&group.kind==native_pass::Kind::Colour&&group.count()&&pass_scene.pipelines.at(group.key.shader<4?group.key.shader:12+group.key.shader-4).velocity)++cells;}
    if((!live&&!gpu&&!cells)||!extent.width||!extent.height)return false;
    // Resident voxel buckets drawn by a velocity twin share one frame entry (their parts carry flag 4096).
    bool voxel_resident=false;if(voxel_resident_frame)for(const auto& b:world.current().voxel_resident_buckets)if(b.count&&b.pipeline<world.pipelines.size()&&world.pipelines[b.pipeline].velocity)voxel_resident=true;
    uint32_t draws=cells+(voxel_resident?1u:0u),palettes=0;if(live)for(const auto& draw:world.current().draws)if(!(draw.packet.flags&(4096|8192))){const auto& pipe=world.pipelines[draw.packet.pipeline];if(pipe.velocity){++draws;if(pipe.bones!=0xFFFFFFFFu)++palettes;}}
    if(!draws&&!gpu)return false;
    gbuffer_velocity.stride=uint32_t((sizeof(GBufferVelocityConstants)+world.alignment-1)/world.alignment*world.alignment);gbuffer_velocity.capacity=draws+(gpu?1u:0u);
    auto& constants=gbuffer_velocity.constants[slot_index];world_buffer(constants,uint64_t(gbuffer_velocity.capacity)*gbuffer_velocity.stride,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);
    for(auto* zero:{&gbuffer_velocity.probe,&gbuffer_velocity.prev_world,&gbuffer_velocity.prev_bones})if(!zero->handle){
        // Rigid owners never index t15/t16; PS probe mode zero selects the computed velocity.
        *zero=make_buffer(64,zero==&gbuffer_velocity.probe?VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT:VK_BUFFER_USAGE_STORAGE_BUFFER_BIT,true);std::memset(zero->mapped,0,64);check(vmaFlushAllocation(allocator,zero->memory,0,64),"flush GBuffer velocity defaults");}
    write_velocity_probe_payload();
    // One previous palette per skinned owner draw; binding 129 is dynamic so each draw selects its own.
    auto& palette=gbuffer_velocity.palettes[slot_index];
    if(palettes){world_buffer(palette,uint64_t(palettes)*gbuffer_velocity.palette_stride,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);gbuffer_velocity.palette_capacity=palettes;}
    auto set=world_set(slot,gbuffer_velocity.layout);
    // Native-cell owners index t15 in the current slot's per-instance history stream; classic owners ignore it.
    auto& cell_history=pass_scene.history_instances[slot_index];bool cell_rows=cells&&cell_history.handle&&!pass_scene.history_offsets.empty()&&cell_history.bytes<=world_storage_range; // bound whole: past the device range, the classic rows
    VkDescriptorBufferInfo infos[]{{constants.handle,0,sizeof(GBufferVelocityConstants)},{gbuffer_velocity.probe.handle,0,16},cell_rows?VkDescriptorBufferInfo{cell_history.handle,0,cell_history.bytes}:VkDescriptorBufferInfo{gbuffer_velocity.prev_world.handle,0,64},palettes?VkDescriptorBufferInfo{palette.handle,0,kSkinPaletteBytes}:VkDescriptorBufferInfo{gbuffer_velocity.prev_bones.handle,0,64}};
    const uint32_t bindings[]{0,1,128,129};const VkDescriptorType types[]{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER_DYNAMIC};
    VkWriteDescriptorSet writes[4]{};for(uint32_t i=0;i<4;++i){writes[i]={VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[i].dstSet=set;writes[i].dstBinding=bindings[i];writes[i].descriptorCount=1;writes[i].descriptorType=types[i];writes[i].pBufferInfo=&infos[i];}
    vkUpdateDescriptorSets(device,4,writes,0,nullptr);gbuffer_velocity.set=set;
    gbuffer_velocity.history=motion_history(slot,motion_signature());gbuffer_velocity.frame=true;
    gbuffer_velocity.voxel_resident=voxel_resident;
    if(voxel_resident){auto c=gbuffer_velocity_frame_constants(slot);c.has_history=gbuffer_velocity.history?1u:0u;c.has_prev_world=c.has_history;gbuffer_velocity.voxel_offset=gbuffer_velocity_store(c);}
    if(gpu){
        // USE_SIMPLE_INSTANCING reads t15 per instance: the adapter resolves instance -> actor through the
        // culled references and reads the replay's previous actor rows; b0 is per frame.
        gbuffer_velocity.indexed_prepared=true;gbuffer_velocity.indexed_ready=prepare_indexed_motion(cmd,slot);
        auto& references=opaque_reference.slots[slot_index].references;auto& previous=indexed_motion.previous_rows[slot_index];bool history=gbuffer_velocity.indexed_ready&&references.handle&&previous.handle;
        auto c=gbuffer_velocity_frame_constants(slot);c.has_history=history?1u:0u;c.prev_count=history?uint32_t(references.bytes/80):0u;std::memcpy(c.camera_delta,gbuffer_velocity.camera_delta,12);
        gbuffer_velocity.gpu_offset=gbuffer_velocity_store(c);auto gpu_set=world_set(slot,gbuffer_velocity.layout);
        VkDescriptorBufferInfo gpu_infos[]{infos[0],infos[1],history?VkDescriptorBufferInfo{previous.handle,0,previous.bytes}:infos[2],history?VkDescriptorBufferInfo{references.handle,0,references.bytes}:infos[3]};
        for(uint32_t i=0;i<4;++i){writes[i].dstSet=gpu_set;writes[i].pBufferInfo=&gpu_infos[i];}vkUpdateDescriptorSets(device,4,writes,0,nullptr);gbuffer_velocity.gpu_set=gpu_set;
    }
    // Declared pack attachments join the scope at their DX11 slot, Target4+slot.
    gbuffer_velocity.attachments=0;
    for(uint32_t s=0;s<3;++s){auto& target=world.attach[s];if(!(target.live||target.declared))continue;ensure_attach_image(target);
        barrier(cmd,target.image.handle,target.sampled?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,target.sampled?VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT:VK_PIPELINE_STAGE_2_NONE,target.sampled?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
        gbuffer_velocity.attachments|=1u<<s;}
    ensure_motion_image();
    barrier(cmd,world.motion.handle,world.motion_sampled?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,world.motion_sampled?VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT:VK_PIPELINE_STAGE_2_NONE,world.motion_sampled?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
    return true;
}
// DX11 indexes t15[SV_InstanceID + InstanceBase]; each cell group starts at its history offset.
void gbuffer_velocity_bind_cell(VkCommandBuffer cmd,WorldSlot& slot,uint32_t group){
    if(!gbuffer_velocity.frame)throw std::runtime_error("native-cell velocity owner drawn outside its prepared GBuffer frame");
    auto& history=pass_scene.history_instances[slot_index];uint32_t at=group<pass_scene.history_offsets.size()?pass_scene.history_offsets[group]:UINT32_MAX;bool known=at!=UINT32_MAX&&history.handle;
    auto c=gbuffer_velocity_frame_constants(slot);c.has_history=known?1u:0u;c.prev_count=known?uint32_t(history.bytes/64):0u;c.instance_base=known?at/64:0u;
    const uint32_t offsets[]{gbuffer_velocity_store(c),0};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,gbuffer_velocity.pipeline_layout,2,1,&gbuffer_velocity.set,2,offsets);
}
void gbuffer_velocity_bind_gpu(VkCommandBuffer cmd,VkPipelineLayout layout){
    if(!gbuffer_velocity.gpu_set)throw std::runtime_error("GPU velocity owner drawn outside its prepared GBuffer frame");
    const uint32_t offsets[]{gbuffer_velocity.gpu_offset,0};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,layout,2,1,&gbuffer_velocity.gpu_set,2,offsets);
}
GBufferVelocityConstants gbuffer_velocity_frame_constants(WorldSlot& slot){
    auto& previous=world.slots[(slot_index+1)%world.slots.size()];GBufferVelocityConstants c{};
    const float* current_vp=reinterpret_cast<const float*>(slot.host_projection.data());
    const float* prior_vp=previous.host_projection_valid?reinterpret_cast<const float*>(previous.host_projection.data()):current_vp;
    // Vulkan compiles Keen geometry with -Zpr; Anomaly.hlsli transposes on load.
    for(uint32_t r=0;r<4;++r)for(uint32_t k=0;k<4;++k){c.view_proj[k*4+r]=current_vp[r*4+k];c.prev_view_proj[k*4+r]=prior_vp[r*4+k];}
    c.size[0]=float(extent.width);c.size[1]=float(extent.height);c.inv_size[0]=1.f/c.size[0];c.inv_size[1]=1.f/c.size[1];c.probe_mode=gbuffer_velocity_probe;return c;
}
uint32_t gbuffer_velocity_store(const GBufferVelocityConstants& c){
    // Atomic: parallel NEW main workers each take their own block; the order of blocks does not matter.
    uint32_t index=std::atomic_ref<uint32_t>(gbuffer_velocity.cursor).fetch_add(1,std::memory_order_relaxed);
    if(index>=gbuffer_velocity.capacity)throw std::runtime_error("GBuffer velocity draw outside its prepared frame budget");
    uint32_t offset=index*gbuffer_velocity.stride;std::memcpy(static_cast<uint8_t*>(gbuffer_velocity.constants[slot_index].mapped)+offset,&c,sizeof(c));return offset;
}
// Writes one draw's AnomalyVelocity block and returns its dynamic offset; palette_offset selects
// the draw's previous bone palette in binding 129 (zero, with bone_count zero, for rigid draws).
uint32_t gbuffer_velocity_draw(WorldSlot& slot,const WorldDraw& draw,uint32_t& palette_offset){
    palette_offset=0;
    if(!gbuffer_velocity.frame)throw std::runtime_error("GBuffer velocity draw outside its prepared frame budget");
    auto& previous=world.slots[(slot_index+1)%world.slots.size()];const auto& pipe=world.pipelines[draw.packet.pipeline];
    auto c=gbuffer_velocity_frame_constants(slot);
    float curr[12]{},prev[12]{};
    bool rows=gbuffer_velocity.history&&motion_rows(slot.host_objects,draw.gpu_object_at,pipe.row0,pipe.row1,pipe.row2,curr)&&motion_rows(previous.host_objects,draw.gpu_object_at,pipe.row0,pipe.row1,pipe.row2,prev);
    if(rows){
        // Old-pipeline PrevRow is currToPrev = Prev * Invert(Curr), applied to camera-relative positions.
        double m[3][3],t[3],inv[3][3];for(uint32_t r=0;r<3;++r){for(uint32_t k=0;k<3;++k)m[r][k]=curr[r*4+k];t[r]=curr[r*4+3];}
        double det=m[0][0]*(m[1][1]*m[2][2]-m[1][2]*m[2][1])-m[0][1]*(m[1][0]*m[2][2]-m[1][2]*m[2][0])+m[0][2]*(m[1][0]*m[2][1]-m[1][1]*m[2][0]);
        if(std::abs(det)>1e-12){
            inv[0][0]=(m[1][1]*m[2][2]-m[1][2]*m[2][1])/det;inv[0][1]=(m[0][2]*m[2][1]-m[0][1]*m[2][2])/det;inv[0][2]=(m[0][1]*m[1][2]-m[0][2]*m[1][1])/det;
            inv[1][0]=(m[1][2]*m[2][0]-m[1][0]*m[2][2])/det;inv[1][1]=(m[0][0]*m[2][2]-m[0][2]*m[2][0])/det;inv[1][2]=(m[0][2]*m[1][0]-m[0][0]*m[1][2])/det;
            inv[2][0]=(m[1][0]*m[2][1]-m[1][1]*m[2][0])/det;inv[2][1]=(m[0][1]*m[2][0]-m[0][0]*m[2][1])/det;inv[2][2]=(m[0][0]*m[1][1]-m[0][1]*m[1][0])/det;
            for(uint32_t r=0;r<3;++r){double w=prev[r*4+3];for(uint32_t k=0;k<3;++k){double v=0;for(uint32_t j=0;j<3;++j)v+=prev[r*4+j]*inv[j][k];c.rows[r][k]=float(v);w-=v*t[k];}c.rows[r][3]=float(w);}
        }else rows=false;
    }
    c.has_history=rows?1u:0u;c.has_prev_world=rows?1u:0u;
    // Matching draw signatures put last frame's palette for this draw at the same object offset.
    if(rows&&pipe.bones!=0xFFFFFFFFu&&uint64_t(draw.gpu_object_at)+pipe.bones+kSkinPaletteBytes<=previous.host_objects.size()){
        uint32_t index=std::atomic_ref<uint32_t>(gbuffer_velocity.palette_cursor).fetch_add(1,std::memory_order_relaxed);
        if(index>=gbuffer_velocity.palette_capacity)throw std::runtime_error("GBuffer velocity palette outside its prepared frame budget");
        palette_offset=index*gbuffer_velocity.palette_stride;
        std::memcpy(static_cast<uint8_t*>(gbuffer_velocity.palettes[slot_index].mapped)+palette_offset,previous.host_objects.data()+draw.gpu_object_at+pipe.bones,kSkinPaletteBytes);
        c.bone_count=kSkinPaletteBones;
    }
    return gbuffer_velocity_store(c);
}
void gbuffer_velocity_end(){
    if(!gbuffer_velocity.frame||!gbuffer_velocity.cursor)return;
    if(gbuffer_velocity.palette_cursor)check(vmaFlushAllocation(allocator,gbuffer_velocity.palettes[slot_index].memory,0,uint64_t(gbuffer_velocity.palette_cursor)*gbuffer_velocity.palette_stride),"flush GBuffer velocity palettes");
    check(vmaFlushAllocation(allocator,gbuffer_velocity.constants[slot_index].memory,0,uint64_t(gbuffer_velocity.cursor)*gbuffer_velocity.stride),"flush GBuffer velocity constants");
}
