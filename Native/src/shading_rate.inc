// Variable-rate shading for the voxel GBuffer pipelines (VK_KHR_fragment_shading_rate, attachment rate).
// SE_VULKAN_SHADING_RATE=1 turns it on (off by default until the visual sign-off); SE_VULKAN_SHADING_RATE_THRESHOLD sets the
// Weber contrast below which a tile axis is shaded at half rate (default 0.05). After the opaque scene is lit, one compute
// pass turns this frame's HDR scene into a rate image (shading_rate_cs); the next frame's GBuffer pass attaches it. Only the
// voxel GBuffer pipelines take the attachment rate (combiner REPLACE); every other pipeline keeps full rate (no rate state:
// 1x1, KEEP), and every world pipeline carries the attachment-compatibility flag dynamic rendering requires. DX11 has no
// shading-rate control. While an upscaler renders below output size (shading_rate.upscaled, set per frame by
// update_mip_bias) no rate image is built or attached: 2x2 shading would undo the upscaler's texture detail.
void init_shading_rate(){
    if(shading_rate.pipeline||!shading_rate.supported)return;
    const bool wave=wave_compute.wave&&wave_compute.fp16;auto path=std::filesystem::path(shader_directory)/(wave?"shading_rate_cs_wave.spv":"shading_rate_cs.spv");std::ifstream f(path,std::ios::binary|std::ios::ate);
    if(!f||f.tellg()<20||f.tellg()>1024*1024||f.tellg()%4)throw std::runtime_error("shading rate shader missing/invalid");
    std::vector<uint32_t> code(static_cast<size_t>(f.tellg())/4);f.seekg(0);f.read(reinterpret_cast<char*>(code.data()),code.size()*4);
    SpvReflectShaderModule r{};auto module=world_shader(code.data(),code.size()*4,VK_SHADER_STAGE_COMPUTE_BIT,r);
    bool valid=r.descriptor_binding_count==3&&r.push_constant_block_count==1&&r.push_constant_blocks[0].size==32;
    for(uint32_t i=0;i<r.descriptor_binding_count;++i){auto& b=r.descriptor_bindings[i];
        valid&=b.set==0&&b.count==1&&((b.binding==0&&b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE&&b.image.dim==SpvDim2D&&!b.image.ms&&!b.image.arrayed)||
            (b.binding==1&&b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_IMAGE)||(b.binding==2&&b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_BUFFER));}
    spvReflectDestroyShaderModule(&r);
    if(!valid){vkDestroyShaderModule(device,module,nullptr);throw std::runtime_error("shading rate shader interface changed");}
    try{
        VkDescriptorSetLayoutBinding bindings[]{{0,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_COMPUTE_BIT,nullptr},{1,VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,1,VK_SHADER_STAGE_COMPUTE_BIT,nullptr},{2,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,1,VK_SHADER_STAGE_COMPUTE_BIT,nullptr}};
        VkDescriptorSetLayoutCreateInfo l{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};l.bindingCount=3;l.pBindings=bindings;check(vkCreateDescriptorSetLayout(device,&l,nullptr,&shading_rate.layout),"shading rate descriptors");
        VkPushConstantRange range{VK_SHADER_STAGE_COMPUTE_BIT,0,32};
        VkPipelineLayoutCreateInfo pl{VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};pl.setLayoutCount=1;pl.pSetLayouts=&shading_rate.layout;pl.pushConstantRangeCount=1;pl.pPushConstantRanges=&range;
        check(vkCreatePipelineLayout(device,&pl,nullptr,&shading_rate.pipeline_layout),"shading rate pipeline layout");
        VkComputePipelineCreateInfo p{VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO};p.stage={VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,nullptr,wave?VkPipelineShaderStageCreateFlags(VK_PIPELINE_SHADER_STAGE_CREATE_REQUIRE_FULL_SUBGROUPS_BIT):0u,VK_SHADER_STAGE_COMPUTE_BIT,module,"main",nullptr};p.layout=shading_rate.pipeline_layout;
        check(vkCreateComputePipelines(device,pipeline_cache,1,&p,nullptr,&shading_rate.pipeline),"shading rate pipeline");
        VkDescriptorPoolSize sizes[]{{VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,2},{VK_DESCRIPTOR_TYPE_STORAGE_IMAGE,2},{VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,2}};
        VkDescriptorPoolCreateInfo pool{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};pool.maxSets=2;pool.poolSizeCount=3;pool.pPoolSizes=sizes;check(vkCreateDescriptorPool(device,&pool,nullptr,&shading_rate.pool),"shading rate pool");
        for(uint32_t i=0;i<2;++i){VkDescriptorSetAllocateInfo a{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};a.descriptorPool=shading_rate.pool;a.descriptorSetCount=1;a.pSetLayouts=&shading_rate.layout;check(vkAllocateDescriptorSets(device,&a,&shading_rate.sets[i]),"shading rate set");
            // Atomics land in device memory (host-visible atomics cross the bus: about 0.2 ms a frame); one copy reads them back.
            shading_rate.tallies[i]=make_buffer(16,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT|VK_BUFFER_USAGE_TRANSFER_SRC_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT,false);
            shading_rate.counts[i]=make_buffer(16,VK_BUFFER_USAGE_TRANSFER_DST_BIT,true,true);}
        vkDestroyShaderModule(device,module,nullptr);
    }catch(...){vkDestroyShaderModule(device,module,nullptr);throw;}
}
// The rate image for this frame's GBuffer pass, or null (off, not built yet, or built for another extent).
const VkRenderingFragmentShadingRateAttachmentInfoKHR* shading_rate_attachment(){
    if(!shading_rate.enabled||shading_rate.upscaled||!shading_rate.ready||!shading_rate.image.view||shading_rate.width!=extent.width||shading_rate.height!=extent.height)return nullptr;
    shading_rate.info=VkRenderingFragmentShadingRateAttachmentInfoKHR{VK_STRUCTURE_TYPE_RENDERING_FRAGMENT_SHADING_RATE_ATTACHMENT_INFO_KHR};
    shading_rate.info.imageView=shading_rate.image.view;shading_rate.info.imageLayout=VK_IMAGE_LAYOUT_FRAGMENT_SHADING_RATE_ATTACHMENT_OPTIMAL_KHR;
    shading_rate.info.shadingRateAttachmentTexelSize={shading_rate.texel,shading_rate.texel};++shading_rate.stats.attached_frames;return &shading_rate.info;
}
// Builds the next frame's rate image from world.hdr (SHADER_READ_ONLY, opaque scene lit and composited).
void build_shading_rate(VkCommandBuffer cmd){
    if(!shading_rate.enabled||!world.hdr.view||!extent.width||!extent.height)return;
    if(shading_rate.upscaled){shading_rate.ready=false;return;} // rates from before the upscaler are stale afterwards
    // A missing or changed shader turns the feature off for the session instead of failing the frame.
    try{init_shading_rate();}catch(const std::exception& e){std::fprintf(stderr,"Variable-rate shading disabled: %s\n",e.what());cleanup_shading_rate();shading_rate.enabled=false;return;}
    // Completed tile counts from this slot's previous use (its fence has signalled).
    if(shading_rate.counted[slot_index]){check(vmaInvalidateAllocation(allocator,shading_rate.counts[slot_index].memory,0,16),"shading rate counts");
        std::memcpy(shading_rate.stats.tiles,shading_rate.counts[slot_index].mapped,16);shading_rate.counted[slot_index]=false;
        const auto* t=shading_rate.stats.tiles;double total=double(t[0])+t[1]+t[2]+t[3];
        if(total>0){record_count("shading rate coarse tile %",100.0*(t[1]+t[2]+t[3])/total);record_count("shading rate 2x2 tile %",100.0*t[3]/total);}}
    const uint32_t texel=shading_rate.texel,w=(extent.width+texel-1)/texel,h=(extent.height+texel-1)/texel;
    VkImageLayout from=VK_IMAGE_LAYOUT_FRAGMENT_SHADING_RATE_ATTACHMENT_OPTIMAL_KHR;
    if(shading_rate.width!=extent.width||shading_rate.height!=extent.height||!shading_rate.image.view){
        retire_image(shading_rate.image);
        shading_rate.image=make_image(w,h,VK_FORMAT_R8_UINT,VK_IMAGE_USAGE_FRAGMENT_SHADING_RATE_ATTACHMENT_BIT_KHR|VK_IMAGE_USAGE_STORAGE_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
        shading_rate.width=extent.width;shading_rate.height=extent.height;shading_rate.ready=false;from=VK_IMAGE_LAYOUT_UNDEFINED;}
    else if(!shading_rate.ready)from=VK_IMAGE_LAYOUT_UNDEFINED;
    auto set=shading_rate.sets[slot_index];
    VkDescriptorImageInfo scene{VK_NULL_HANDLE,world.hdr.view,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL},rates{VK_NULL_HANDLE,shading_rate.image.view,VK_IMAGE_LAYOUT_GENERAL};
    VkDescriptorBufferInfo counts{shading_rate.tallies[slot_index].handle,0,16};
    VkWriteDescriptorSet writes[3]{};for(uint32_t i=0;i<3;++i){writes[i].sType=VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;writes[i].dstSet=set;writes[i].dstBinding=i;writes[i].descriptorCount=1;}
    writes[0].descriptorType=VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;writes[0].pImageInfo=&scene;writes[1].descriptorType=VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;writes[1].pImageInfo=&rates;
    writes[2].descriptorType=VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;writes[2].pBufferInfo=&counts;vkUpdateDescriptorSets(device,3,writes,0,nullptr);
    vkCmdFillBuffer(cmd,shading_rate.tallies[slot_index].handle,0,16,0);
    VkBufferMemoryBarrier2 cleared{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2};cleared.srcStageMask=VK_PIPELINE_STAGE_2_CLEAR_BIT;cleared.srcAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;
    cleared.dstStageMask=VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;cleared.dstAccessMask=VK_ACCESS_2_SHADER_STORAGE_READ_BIT|VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;
    cleared.srcQueueFamilyIndex=cleared.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;cleared.buffer=counts.buffer;cleared.size=VK_WHOLE_SIZE;
    VkImageMemoryBarrier2 writable{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};
    writable.srcStageMask=from==VK_IMAGE_LAYOUT_UNDEFINED?VK_PIPELINE_STAGE_2_NONE:VK_PIPELINE_STAGE_2_FRAGMENT_SHADING_RATE_ATTACHMENT_BIT_KHR;
    writable.srcAccessMask=from==VK_IMAGE_LAYOUT_UNDEFINED?0:VK_ACCESS_2_FRAGMENT_SHADING_RATE_ATTACHMENT_READ_BIT_KHR;
    writable.dstStageMask=VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;writable.dstAccessMask=VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;writable.oldLayout=from;writable.newLayout=VK_IMAGE_LAYOUT_GENERAL;
    writable.srcQueueFamilyIndex=writable.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;writable.image=shading_rate.image.handle;writable.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};
    {VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.bufferMemoryBarrierCount=1;d.pBufferMemoryBarriers=&cleared;d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&writable;vkCmdPipelineBarrier2(cmd,&d);}
    struct{uint32_t width,height,tile,reserved;float threshold,pad[3];} constants{extent.width,extent.height,texel,0,shading_rate.threshold,{}};
    vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,shading_rate.pipeline);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_COMPUTE,shading_rate.pipeline_layout,0,1,&set,0,nullptr);
    vkCmdPushConstants(cmd,shading_rate.pipeline_layout,VK_SHADER_STAGE_COMPUTE_BIT,0,32,&constants);vkCmdDispatch(cmd,w,h,1);
    VkImageMemoryBarrier2 attach=writable;attach.srcStageMask=VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;attach.srcAccessMask=VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;
    attach.dstStageMask=VK_PIPELINE_STAGE_2_FRAGMENT_SHADING_RATE_ATTACHMENT_BIT_KHR;attach.dstAccessMask=VK_ACCESS_2_FRAGMENT_SHADING_RATE_ATTACHMENT_READ_BIT_KHR;
    attach.oldLayout=VK_IMAGE_LAYOUT_GENERAL;attach.newLayout=VK_IMAGE_LAYOUT_FRAGMENT_SHADING_RATE_ATTACHMENT_OPTIMAL_KHR;
    VkBufferMemoryBarrier2 tallied=cleared;tallied.srcStageMask=VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;tallied.srcAccessMask=VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT;tallied.dstStageMask=VK_PIPELINE_STAGE_2_COPY_BIT;tallied.dstAccessMask=VK_ACCESS_2_TRANSFER_READ_BIT;
    {VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.bufferMemoryBarrierCount=1;d.pBufferMemoryBarriers=&tallied;d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&attach;vkCmdPipelineBarrier2(cmd,&d);}
    VkBufferCopy copy{0,0,16};vkCmdCopyBuffer(cmd,shading_rate.tallies[slot_index].handle,shading_rate.counts[slot_index].handle,1,&copy);
    VkBufferMemoryBarrier2 host=cleared;host.buffer=shading_rate.counts[slot_index].handle;host.srcStageMask=VK_PIPELINE_STAGE_2_COPY_BIT;host.srcAccessMask=VK_ACCESS_2_TRANSFER_WRITE_BIT;host.dstStageMask=VK_PIPELINE_STAGE_2_HOST_BIT;host.dstAccessMask=VK_ACCESS_2_HOST_READ_BIT;
    {VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.bufferMemoryBarrierCount=1;d.pBufferMemoryBarriers=&host;vkCmdPipelineBarrier2(cmd,&d);}
    shading_rate.ready=true;shading_rate.counted[slot_index]=true;++shading_rate.stats.built_frames;
}
void cleanup_shading_rate(){
    if(shading_rate.pipeline)vkDestroyPipeline(device,shading_rate.pipeline,nullptr);if(shading_rate.pipeline_layout)vkDestroyPipelineLayout(device,shading_rate.pipeline_layout,nullptr);
    if(shading_rate.pool)vkDestroyDescriptorPool(device,shading_rate.pool,nullptr);if(shading_rate.layout)vkDestroyDescriptorSetLayout(device,shading_rate.layout,nullptr);
    for(auto& b:shading_rate.counts)destroy_buffer(b);for(auto& b:shading_rate.tallies)destroy_buffer(b);destroy_image(shading_rate.image);
    shading_rate.pipeline={};shading_rate.pipeline_layout={};shading_rate.pool={};shading_rate.layout={};shading_rate.ready=false;shading_rate.width=shading_rate.height=0;
}
