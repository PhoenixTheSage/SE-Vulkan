VkFormat voxel_format(uint32_t f,bool s){static const VkFormat a[]{VK_FORMAT_R8G8B8A8_UNORM,VK_FORMAT_B8G8R8A8_UNORM,VK_FORMAT_BC1_RGBA_UNORM_BLOCK,VK_FORMAT_BC2_UNORM_BLOCK,VK_FORMAT_BC3_UNORM_BLOCK,VK_FORMAT_BC4_UNORM_BLOCK,VK_FORMAT_BC5_UNORM_BLOCK,VK_FORMAT_BC6H_UFLOAT_BLOCK,VK_FORMAT_BC7_UNORM_BLOCK};static const VkFormat b[]{VK_FORMAT_R8G8B8A8_SRGB,VK_FORMAT_B8G8R8A8_SRGB,VK_FORMAT_BC1_RGBA_SRGB_BLOCK,VK_FORMAT_BC2_SRGB_BLOCK,VK_FORMAT_BC3_SRGB_BLOCK,VK_FORMAT_BC4_UNORM_BLOCK,VK_FORMAT_BC5_UNORM_BLOCK,VK_FORMAT_BC6H_UFLOAT_BLOCK,VK_FORMAT_BC7_SRGB_BLOCK};return s?b[f]:a[f];}
// Immutable material groups and array images. Replacements retire on the same
// reserved upload/graphics timeline as other world resources.
void upload_voxel_array(uint64_t id,uint32_t width,uint32_t height,uint32_t format,bool srgb,uint32_t layers,uint32_t mips,const void* data,uint64_t bytes){
    if(recording || !id || !data || !width || !height || width>16384 || height>16384 || !layers || layers>256 || !mips || mips>15 || format>8)throw std::runtime_error("invalid voxel array upload");
    uint32_t max_mips=1;for(uint32_t n=std::max(width,height);n>1;n>>=1)++max_mips;if(mips>max_mips)throw std::runtime_error("voxel mip count exceeds dimensions");
    uint64_t expected=0;std::vector<VkBufferImageCopy> copies;
    for(uint32_t layer=0;layer<layers;++layer)for(uint32_t mip=0;mip<mips;++mip){uint32_t w=std::max(1u,width>>mip),h=std::max(1u,height>>mip);VkBufferImageCopy c{};c.bufferOffset=expected;c.imageSubresource={VK_IMAGE_ASPECT_COLOR_BIT,mip,layer,1};c.imageExtent={w,h,1};copies.push_back(c);expected+=format<2?uint64_t(w)*h*4:uint64_t((w+3)/4)*((h+3)/4)*(format==2||format==5?8:16);}
    if(bytes!=expected || bytes>512ull*1024*1024)throw std::runtime_error("voxel array byte count/budget mismatch");
    Image image{};Buffer staging{};try{image=make_image(width,height,voxel_format(format,srgb),VK_IMAGE_USAGE_TRANSFER_DST_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_COLOR_BIT,mips,layers,true);staging=make_buffer(bytes,VK_BUFFER_USAGE_TRANSFER_SRC_BIT,true);std::memcpy(staging.mapped,data,bytes);check(vmaFlushAllocation(allocator,staging.memory,0,bytes),"flush voxel array upload");
        immediate([&](VkCommandBuffer cmd){barrier(cmd,image.handle,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_NONE,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,mips,layers);vkCmdCopyBufferToImage(cmd,staging.handle,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,uint32_t(copies.size()),copies.data());barrier(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,mips,layers);});destroy_buffer(staging);
        auto it=world.arrays.find(id);if(it!=world.arrays.end()){Texture t{};t.image=it->second;retired.push_back({next_completion,t,{}});it->second=image;recycle_cached_array(id);}else world.arrays.emplace(id,image);stats.uploaded_bytes+=bytes;
    }catch(...){if(batching_uploads){flush_uploads();wait(next_completion);}destroy_buffer(staging);destroy_image(image);throw;}
}
void set_voxel_material(uint64_t id,const void* constants,uint32_t bytes,const uint64_t* arrays,uint64_t random){
    if(recording || !id || !constants || bytes!=30720 || !arrays || (random && !textures.count(random)))throw std::runtime_error("invalid voxel material constants");for(uint32_t i=0;i<3;++i)if(!world.arrays.count(arrays[i]))throw std::runtime_error("missing voxel array");
    VoxelMaterial m{};m.constants=make_buffer(bytes,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT,true);std::memcpy(m.constants.mapped,constants,bytes);try{check(vmaFlushAllocation(allocator,m.constants.memory,0,bytes),"flush voxel material constants");}catch(...){destroy_buffer(m.constants);throw;}std::copy(arrays,arrays+3,m.arrays);m.random=random;if(world.voxel_resident_requested){m.host.assign(static_cast<const uint8_t*>(constants),static_cast<const uint8_t*>(constants)+bytes);m.stamp=++world.voxel_material_stamp;}
    auto it=world.voxel_materials.find(id);if(it!=world.voxel_materials.end()){Mesh old{};old.vertices=it->second.constants;retired.push_back({next_completion,{},old});it->second=m;recycle_cached_voxel(id);}else world.voxel_materials.emplace(id,m);
    voxel_bindless_assign(id);
}
// Resident voxel main view (default; SE_VULKAN_VOXEL_BINDLESS=0 turns it off): a material group keeps one bindless slot while it lives; a
// replacement keeps its slot. The cell emission job reads the slot table, so it is joined first. Prepared world
// slots copy the table when its version moves (prepare_voxel_resident).
void voxel_bindless_assign(uint64_t id){
    if(!world.voxel_resident_requested)return;settle_cells();
    if(world.voxel_bindless_slots.count(id)){++world.voxel_bindless_version;return;}
    for(uint32_t k=0;k<world.voxel_bindless_ids.size();++k)if(!world.voxel_bindless_ids[k]){world.voxel_bindless_ids[k]=id;world.voxel_bindless_slots.emplace(id,k);std::atomic_ref<uint32_t>(world.voxel_bindless_used).store(uint32_t(world.voxel_bindless_slots.size()),std::memory_order_relaxed);++world.voxel_bindless_version;return;}
    record_count("voxel resident slots exhausted",1.0);
}
void voxel_bindless_release(uint64_t id){
    if(!world.voxel_resident_requested)return;auto it=world.voxel_bindless_slots.find(id);if(it==world.voxel_bindless_slots.end())return;settle_cells();
    world.voxel_bindless_ids[it->second]=0;world.voxel_bindless_slots.erase(it);std::atomic_ref<uint32_t>(world.voxel_bindless_used).store(uint32_t(world.voxel_bindless_slots.size()),std::memory_order_relaxed);++world.voxel_bindless_version;
}
void init_voxel_copy(){
    if(world.copy_layout)return;
    VkDescriptorSetLayoutBinding bindings[]{{0,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr},{1,VK_DESCRIPTOR_TYPE_SAMPLER,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr}};
    VkDescriptorSetLayoutCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};info.bindingCount=2;info.pBindings=bindings;check(vkCreateDescriptorSetLayout(device,&info,nullptr,&world.copy_layout),"create voxel normalization layout");world.copy_pipeline_layout=world_pipeline_layout(world.copy_layout);
    auto pixel=world_file_shader("voxel_copy_ps");try{for(uint32_t i=0;i<2;++i){VkFormat format=i?VK_FORMAT_R8G8B8A8_SRGB:VK_FORMAT_R8G8B8A8_UNORM;world.copy_pipelines[i]=world_graphics(world.fullscreen,"__vertex_shader",pixel,"main",world.copy_pipeline_layout,{{0,24,VK_VERTEX_INPUT_RATE_VERTEX}},world.fullscreen_attributes,&format,1,false);}vkDestroyShaderModule(device,pixel,nullptr);}catch(...){vkDestroyShaderModule(device,pixel,nullptr);throw;}
}
// Compressed voxel arrays (SE_VULKAN_VOXEL_COMPRESSED_ARRAYS=0 normalizes every layer into RGBA8): when every source
// is BC7 in the array's color space, square and of one size, the array keeps BC7 and takes each source's own mips by
// copy, from the mip that matches the requested size; 4x4 one-block pattern textures (missing channels) repeat their
// block over every mip, as DX11's MyFileArrayTexture does with CopySubresourceRegion and byte patterns. RGBA8 arrays
// are four times the texture traffic for the voxel pixel shader, which samples color, normal and extension maps
// triplanar for up to three materials (planet terrain was 0.70 ms of a 1.79 ms GPU frame against DX11's 1.01 ms).
// Any other source mix keeps the normalizing path.
bool voxel_compressed_arrays=env_flag("SE_VULKAN_VOXEL_COMPRESSED_ARRAYS",true);
uint64_t voxel_compressed_builds{},voxel_normalized_builds{};std::array<uint64_t,4> voxel_normalized_reasons{};VkFormat voxel_last_foreign_format{};uint32_t voxel_last_sizes[2]{};
bool build_compressed_voxel_array(uint64_t id,uint32_t size,bool srgb,const uint64_t* sources,uint32_t layers){
    // The array takes the sources' shared block format (BC7 color/extension, BC3 normal-gloss in vanilla); pattern
    // layers are BC7 blocks, so they join only a BC7 array.
    const VkFormat pattern_format=srgb?VK_FORMAT_BC7_SRGB_BLOCK:VK_FORMAT_BC7_UNORM_BLOCK;VkFormat format{};
    for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(!t.has_block){format=t.source_format;break;}}
    if(!format)format=pattern_format;
    const bool block_format=format==VK_FORMAT_BC1_RGBA_UNORM_BLOCK||format==VK_FORMAT_BC1_RGBA_SRGB_BLOCK||(format>=VK_FORMAT_BC2_UNORM_BLOCK&&format<=VK_FORMAT_BC7_SRGB_BLOCK);
    uint32_t base=0;
    for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(!block_format||t.source_format!=format||(t.has_block&&format!=pattern_format)){voxel_last_foreign_format=t.source_format;++voxel_normalized_reasons[0];return ++voxel_normalized_builds,false;}if(t.has_block)continue;
        if(t.source_width!=t.source_height||(base&&t.source_width!=base)){voxel_last_sizes[0]=base;voxel_last_sizes[1]=t.source_width;++voxel_normalized_reasons[1];return ++voxel_normalized_builds,false;}base=t.source_width;}
    uint32_t target=base?std::min(size,base):size,skip=0;if(base){while((base>>skip)>target)++skip;if((base>>skip)!=target){++voxel_normalized_reasons[2];return ++voxel_normalized_builds,false;}}
    uint32_t mips=1;for(uint32_t n=target;n>1;n>>=1)++mips;
    for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(t.has_block)continue;if(t.source_mips<=skip){++voxel_normalized_reasons[3];return ++voxel_normalized_builds,false;}mips=std::min(mips,t.source_mips-skip);}
    if(!mips)return ++voxel_normalized_builds,false;
    // Pattern layers: one staging run of the repeated block, large enough for mip 0.
    uint64_t pattern_bytes=0;for(uint32_t i=0;i<layers;++i)if(textures.at(sources[i]).has_block){pattern_bytes=uint64_t((target+3)/4)*((target+3)/4)*16;break;}
    std::vector<uint64_t> pattern_at(layers,~0ull);std::vector<uint64_t> pattern_keys;Buffer staging{};
    for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(!t.has_block)continue;uint64_t key=0;std::memcpy(&key,t.block.data(),8);uint64_t key2=0;std::memcpy(&key2,t.block.data()+8,8);
        uint32_t k=0;for(;k<pattern_keys.size()/2;++k)if(pattern_keys[k*2]==key&&pattern_keys[k*2+1]==key2)break;if(k==pattern_keys.size()/2){pattern_keys.push_back(key);pattern_keys.push_back(key2);}pattern_at[i]=k*pattern_bytes;}
    Image image{};
    try{
        if(pattern_bytes){staging=make_buffer(pattern_bytes*(pattern_keys.size()/2),VK_BUFFER_USAGE_TRANSFER_SRC_BIT,true);auto* bytes=static_cast<uint8_t*>(staging.mapped);
            for(uint32_t i=0;i<layers;++i){if(pattern_at[i]==~0ull)continue;const auto& block=textures.at(sources[i]).block;for(uint64_t at=0;at<pattern_bytes;at+=16)std::memcpy(bytes+pattern_at[i]+at,block.data(),16);}
            check(vmaFlushAllocation(allocator,staging.memory,0,VK_WHOLE_SIZE),"flush voxel pattern staging");}
        image=make_image(target,target,format,VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT,VK_IMAGE_ASPECT_COLOR_BIT,mips,layers,true);
        immediate([&](VkCommandBuffer cmd){
            barrier(cmd,image.handle,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_NONE,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,mips,layers);
            std::vector<VkImage> moved;
            for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(t.has_block||std::find(moved.begin(),moved.end(),t.image.handle)!=moved.end())continue;moved.push_back(t.image.handle);
                barrier(cmd,t.image.handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,t.source_mips);}
            for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);
                for(uint32_t m=0;m<mips;++m){uint32_t extent=std::max(1u,target>>m);
                    if(t.has_block){VkBufferImageCopy c{};c.bufferOffset=pattern_at[i];c.imageSubresource={VK_IMAGE_ASPECT_COLOR_BIT,m,i,1};c.imageExtent={extent,extent,1};vkCmdCopyBufferToImage(cmd,staging.handle,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&c);}
                    else{VkImageCopy c{};c.srcSubresource={VK_IMAGE_ASPECT_COLOR_BIT,m+skip,0,1};c.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,m,i,1};c.extent={extent,extent,1};vkCmdCopyImage(cmd,t.image.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&c);}}}
            for(VkImage handle:moved){uint32_t source_mips=1;for(uint32_t i=0;i<layers;++i){const auto& t=textures.at(sources[i]);if(t.image.handle==handle){source_mips=t.source_mips;break;}}
                barrier(cmd,handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,0,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,source_mips);}
            barrier(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,mips,layers);
        });
        if(staging.handle)destroy_buffer(staging);
        auto it=world.arrays.find(id);if(it!=world.arrays.end()){Texture t{};t.image=it->second;retired.push_back({next_completion,t,{}});it->second=image;recycle_cached_array(id);}else world.arrays.emplace(id,image);
        ++voxel_compressed_builds;return true;
    }catch(...){flush_uploads();wait(next_completion);if(staging.handle)destroy_buffer(staging);destroy_image(image);throw;}
}
void build_voxel_array(uint64_t id,uint32_t size,bool srgb,const uint64_t* sources,uint32_t layers){
    if(recording||!id||!sources||!layers||layers>256||size<1||size>2048||!world.fullscreen)throw std::runtime_error("invalid normalized voxel array");for(uint32_t i=0;i<layers;++i)if(!textures.count(sources[i]))throw std::runtime_error("missing voxel normalization source");
    if(voxel_compressed_arrays&&build_compressed_voxel_array(id,size,srgb,sources,layers))return;
    init_voxel_copy();uint32_t mips=1;for(uint32_t n=size;n>1;n>>=1)++mips;
    Image image{};AtlasTransient transient{};
    try{
        image=make_image(size,size,srgb?VK_FORMAT_R8G8B8A8_SRGB:VK_FORMAT_R8G8B8A8_UNORM,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT,VK_IMAGE_ASPECT_COLOR_BIT,mips,layers,true);
        for(uint32_t i=0;i<layers;++i){VkImageViewCreateInfo v{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};v.image=image.handle;v.viewType=VK_IMAGE_VIEW_TYPE_2D;v.format=srgb?VK_FORMAT_R8G8B8A8_SRGB:VK_FORMAT_R8G8B8A8_UNORM;v.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,i,1};VkImageView view{};check(vkCreateImageView(device,&v,nullptr,&view),"create voxel atlas layer view");transient.views.push_back(view);
            auto set=allocate_set(world.copy_layout);transient.sets.push_back(set);world_write_image(set,0,textures.at(sources[i]).image.view);world_write_image(set,1,{},sprite_sampler,true);}
        immediate([&](VkCommandBuffer cmd){
            barrier(cmd,image.handle,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_NONE,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,mips,layers);
            barrier(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,1,layers);
            for(uint32_t i=0;i<layers;++i){VkRenderingAttachmentInfo a{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};a.imageView=transient.views[i];a.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;a.loadOp=VK_ATTACHMENT_LOAD_OP_DONT_CARE;a.storeOp=VK_ATTACHMENT_STORE_OP_STORE;VkRenderingInfo r{VK_STRUCTURE_TYPE_RENDERING_INFO};r.renderArea={{0,0},{size,size}};r.layerCount=1;r.colorAttachmentCount=1;r.pColorAttachments=&a;vkCmdBeginRendering(cmd,&r);vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.copy_pipelines[srgb?1:0]);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.copy_pipeline_layout,0,1,&transient.sets[i],0,nullptr);VkDeviceSize zero=0;vkCmdBindVertexBuffers(cmd,0,1,&world.quad.handle,&zero);world_viewport(cmd,size,size);vkCmdDraw(cmd,3,1,0,0);vkCmdEndRendering(cmd);}
            auto mip_barrier=[&](uint32_t mip,VkImageLayout old,VkImageLayout next,VkPipelineStageFlags2 stage,VkAccessFlags2 access){VkImageMemoryBarrier2 b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};b.srcStageMask=stage;b.srcAccessMask=access;b.dstStageMask=VK_PIPELINE_STAGE_2_TRANSFER_BIT;b.dstAccessMask=VK_ACCESS_2_TRANSFER_READ_BIT;b.oldLayout=old;b.newLayout=next;b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;b.image=image.handle;b.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,mip,1,0,layers};VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.imageMemoryBarrierCount=1;d.pImageMemoryBarriers=&b;vkCmdPipelineBarrier2(cmd,&d);};
            mip_barrier(0,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
            for(uint32_t mip=1;mip<mips;++mip){VkImageBlit blit{};blit.srcSubresource={VK_IMAGE_ASPECT_COLOR_BIT,mip-1,0,layers};blit.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,mip,0,layers};blit.srcOffsets[1]={int32_t(std::max(1u,size>>(mip-1))),int32_t(std::max(1u,size>>(mip-1))),1};blit.dstOffsets[1]={int32_t(std::max(1u,size>>mip)),int32_t(std::max(1u,size>>mip)),1};vkCmdBlitImage(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&blit,VK_FILTER_LINEAR);mip_barrier(mip,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);}
            barrier(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT|VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,mips,layers);
        });
        transient.completion=next_completion;world.atlas_transients.push_back(std::move(transient));auto it=world.arrays.find(id);if(it!=world.arrays.end()){Texture t{};t.image=it->second;retired.push_back({next_completion,t,{}});it->second=image;recycle_cached_array(id);}else world.arrays.emplace(id,image);
    }catch(...){flush_uploads();wait(next_completion);for(auto view:transient.views)vkDestroyImageView(device,view,nullptr);for(auto set:transient.sets)vkFreeDescriptorSets(device,descriptors,1,&set);destroy_image(image);throw;}
}
// One frame's voxel cell geometry changes (sevk_apply_voxel_meshes). Per-part calls paid the API
// lock, a cell settle, a staging allocation, two barrier calls and (on removal) a full collect each;
// a fast planet flight makes ~7,500 uploads and as many removals in one clipmap update. Here the
// cells settle once, uploads share 16 MiB staging chunks with merged barriers, and collection runs
// once. Uploads apply before removals: ids are never reused, so order between them is free.
// Voxel parts suballocate shared vertex/index pages (the geometry arena) even when the world arena
// is off: two buffer creations per part were most of the remaining ~50 us per uploaded part.
// SE_VULKAN_VOXEL_ARENA=0 keeps standalone buffers unless the world arena is on.
bool voxel_arena=[]{const char* v=std::getenv("SE_VULKAN_VOXEL_ARENA");return !(v&&std::strcmp(v,"0")==0);}();
// A batch of new meshes (ids not reused): shared 16 MiB staging chunks with merged barriers, suballocated from the
// geometry pages when the arena is on. draw_count is the mesh's index_count (foliage: points, with 3 dummy indices).
struct MeshBatchItem {uint64_t id;const void* vertices;const uint32_t* indices;uint32_t vertex_count,index_count,draw_count;};
void upload_mesh_batch(const MeshBatchItem* uploads,uint32_t count,uint32_t stride){
    for(uint32_t u=0;u<count;++u){const auto& x=uploads[u];
        if(!x.id || !x.vertices || !x.indices || !x.vertex_count || x.vertex_count>10000000 || !x.index_count || x.index_count%3 || x.index_count>30000000)throw std::runtime_error("invalid world mesh");
        for(uint32_t i=0;i<x.index_count;++i)if(x.indices[i]>=x.vertex_count)throw std::runtime_error("world index outside vertex array");}
    constexpr uint64_t chunk_limit=16ull*1024*1024;
    std::vector<Mesh> made;std::vector<uint64_t> offsets;std::vector<VkBufferMemoryBarrier2> barriers;
    for(uint32_t begin=0;begin<count;){
        uint32_t end=begin;uint64_t bytes=0;
        while(end<count){uint64_t b=uint64_t(uploads[end].vertex_count)*stride+uint64_t(uploads[end].index_count)*4;if(end>begin && bytes+b>chunk_limit)break;bytes+=b;++end;}
        made.assign(end-begin,Mesh{});offsets.assign(end-begin,0);Buffer staging{};
        try{
            staging=make_buffer(bytes,VK_BUFFER_USAGE_TRANSFER_SRC_BIT,true);uint64_t at=0;
            for(uint32_t u=begin;u<end;++u){
                const auto& x=uploads[u];auto& m=made[u-begin];uint64_t vb=uint64_t(x.vertex_count)*stride,ib=uint64_t(x.index_count)*4;
                std::memcpy(static_cast<uint8_t*>(staging.mapped)+at,x.vertices,vb);std::memcpy(static_cast<uint8_t*>(staging.mapped)+at+vb,x.indices,ib);offsets[u-begin]=at;at+=vb+ib;
                m.vertex_stride=stride;m.index_count=x.draw_count;
                if(world.geometry_arena_requested||voxel_arena){auto v=allocate_geometry(world.vertex_pages,vb,stride,VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
                    m.vertex_page=v.page;m.vertex_offset=v.offset;m.vertex_allocation=v.allocation;m.vertices.handle=world.vertex_pages[v.page].buffer.handle;m.vertices.bytes=vb;
                    auto i=allocate_geometry(world.index_pages,ib,4,VK_BUFFER_USAGE_INDEX_BUFFER_BIT);
                    m.index_page=i.page;m.index_offset=i.offset;m.index_allocation=i.allocation;m.indices.handle=world.index_pages[i.page].buffer.handle;m.indices.bytes=ib;
                }else{m.vertices=make_buffer(vb,ray_geometry_usage(VK_BUFFER_USAGE_TRANSFER_DST_BIT|VK_BUFFER_USAGE_VERTEX_BUFFER_BIT),false);m.indices=make_buffer(ib,ray_geometry_usage(VK_BUFFER_USAGE_TRANSFER_DST_BIT|VK_BUFFER_USAGE_INDEX_BUFFER_BIT),false);}
            }
            check(vmaFlushAllocation(allocator,staging.memory,0,bytes),"flush mesh batch");
            immediate([&](VkCommandBuffer cmd){
                auto add=[&](VkBuffer buffer,VkDeviceSize offset,VkDeviceSize size,VkPipelineStageFlags2 src,VkAccessFlags2 src_access,VkPipelineStageFlags2 dst,VkAccessFlags2 dst_access){
                    VkBufferMemoryBarrier2 b{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2};b.srcStageMask=src;b.srcAccessMask=src_access;b.dstStageMask=dst;b.dstAccessMask=dst_access;
                    b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;b.buffer=buffer;b.offset=offset;b.size=size;barriers.push_back(b);};
                auto emit=[&]{if(barriers.empty())return;VkDependencyInfo d{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};d.bufferMemoryBarrierCount=uint32_t(barriers.size());d.pBufferMemoryBarriers=barriers.data();vkCmdPipelineBarrier2(cmd,&d);barriers.clear();};
                barriers.clear();
                // Arena ranges may have been read by an earlier frame before their previous owner retired.
                for(auto& m:made)if(m.vertex_allocation){
                    add(m.vertices.handle,m.vertex_offset,m.vertices.bytes,VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT|VK_ACCESS_2_INDEX_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
                    add(m.indices.handle,m.index_offset,m.indices.bytes,VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT|VK_ACCESS_2_INDEX_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);}
                emit();
                for(size_t k=0;k<made.size();++k){auto& m=made[k];
                    VkBufferCopy v{offsets[k],m.vertex_offset,m.vertices.bytes},i{offsets[k]+m.vertices.bytes,m.index_offset,m.indices.bytes};
                    vkCmdCopyBuffer(cmd,staging.handle,m.vertices.handle,1,&v);vkCmdCopyBuffer(cmd,staging.handle,m.indices.handle,1,&i);
                    add(m.vertices.handle,m.vertex_offset,m.vertices.bytes,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,VK_ACCESS_2_VERTEX_ATTRIBUTE_READ_BIT);
                    add(m.indices.handle,m.index_offset,m.indices.bytes,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_VERTEX_INPUT_BIT,VK_ACCESS_2_INDEX_READ_BIT);}
                emit();});
            destroy_buffer(staging);
            for(uint32_t u=begin;u<end;++u){
                auto& m=made[u-begin];uint64_t id=uploads[u].id;uint64_t uploaded=m.vertices.bytes+m.indices.bytes;
                m.ray_stamp=++ray.geometry_stamp;invalidate_world_recipes(3,id,false,false);
                auto old=world.meshes.find(id);if(old!=world.meshes.end()){saved_shadows=false;retired.push_back({next_completion,{},old->second});old->second=std::move(m);}else world.meshes.emplace(id,std::move(m));
                m=Mesh{};stats.uploaded_bytes+=uploaded;
            }
        }catch(...){destroy_buffer(staging);for(auto& m:made)destroy_mesh(m);throw;}
        begin=end;
    }
}
void apply_voxel_meshes(const SevkVoxelMeshUpload* uploads,uint32_t count,const uint64_t* removes,uint32_t remove_count){
    if(recording || (count && !uploads) || (remove_count && !removes))throw std::runtime_error("invalid voxel mesh batch");
    for(uint32_t r=0;r<remove_count;++r)if(!removes[r])throw std::runtime_error("invalid resource kind/id");
    if(!count && !remove_count)return;
    std::vector<MeshBatchItem> items(count);for(uint32_t u=0;u<count;++u){const auto& x=uploads[u];items[u]={x.id,x.vertices,x.indices,x.vertex_count,x.index_count,x.index_count};}
    using clock=std::chrono::steady_clock;auto ns=[](clock::time_point a,clock::time_point b){return uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(b-a).count());};
    auto t0=clock::now();settle_cells();auto t1=clock::now();upload_mesh_batch(items.data(),count,24);auto t2=clock::now();
    remove_mesh_batch(removes,remove_count);auto t3=clock::now();
    auto& s=voxels.stats;++s.mesh_batches;s.mesh_uploads+=count;s.mesh_removes+=remove_count;s.mesh_settle_ns+=ns(t0,t1);s.mesh_upload_ns+=ns(t1,t2);s.mesh_remove_ns+=ns(t2,t3);
}
void remove_mesh_batch(const uint64_t* removes,uint32_t remove_count){
    using clock=std::chrono::steady_clock;uint64_t invalidate_ns=0;
    for(uint32_t r=0;r<remove_count;++r){
        uint64_t id=removes[r];auto ta=clock::now();invalidate_world_recipes(3,id,true,false);invalidate_ns+=uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(clock::now()-ta).count());
        auto it=world.meshes.find(id);if(it!=world.meshes.end()){retired.push_back({next_completion,{},it->second});world.meshes.erase(it);++world_mesh_revision;}
    }
    auto tc=clock::now();stats.textures=textures.size();stats.meshes=meshes.size();collect();
    voxels.stats.remove_invalidate_ns+=invalidate_ns;voxels.stats.remove_collect_ns+=uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(clock::now()-tc).count());
}
// One frame's foliage stream changes (sevk_apply_foliage, deferrable): uploads then removals, in one batch on the
// geometry pages. Per-stream sevk_upload_foliage/sevk_remove_resource were plain calls: each waited for the recording
// and the cell-emission job and made three buffers; at 1500 m/s that cost about 0.7 ms per call on the build thread.
void apply_foliage(const SevkFoliageUpload* uploads,uint32_t count,const SevkFoliagePoint* points,uint64_t point_count,const uint64_t* removes,uint32_t remove_count){
    if(recording || (count && (!uploads || !points)) || (remove_count && !removes))throw std::runtime_error("invalid foliage batch");
    for(uint32_t r=0;r<remove_count;++r)if(!removes[r])throw std::runtime_error("invalid resource kind/id");
    static const uint32_t dummy[3]{};std::vector<MeshBatchItem> items(count);uint64_t at=0;
    for(uint32_t u=0;u<count;++u){const auto& x=uploads[u];if(!x.id || !x.count || x.count>4000000 || at+x.count>point_count)throw std::runtime_error("invalid foliage upload");
        items[u]={x.id,points+at,dummy,x.count,3,x.count};at+=x.count;}
    if(at!=point_count)throw std::runtime_error("foliage point count mismatch");
    if(!count && !remove_count)return;
    settle_cells();upload_mesh_batch(items.data(),count,16);
    if(remove_count)remove_mesh_batch(removes,remove_count);else{stats.textures=textures.size();stats.meshes=meshes.size();}
}
