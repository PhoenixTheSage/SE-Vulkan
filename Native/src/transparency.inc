void prepare_csm(VkCommandBuffer cmd){
    // The stock shader consumes a layered CSM and UV-space matrices.
    world_buffer(transparency.shadow_constants[slot_index],1200,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);// Built in a local block and copied once: the mapped buffer is write-combined, and the loops below read back what
    // they wrote (about 80 us of uncached reads on the recording thread).
    alignas(16) float local[300]{};auto* cs=local;
    for(uint32_t i=0;i<8;++i){float* m=cs+i*16;if(i<shadow_count){std::memcpy(m,shadow_matrices[i],64);for(uint32_t row=0;row<4;++row){m[row*4]=.5f*(m[row*4]+m[row*4+3]);m[row*4+1]=.5f*(-m[row*4+1]+m[row*4+3]);}}else m[0]=m[5]=m[10]=m[15]=1;std::memcpy(cs+128+i*16,m,64);for(uint32_t axis=0;axis<3;++axis){float scale=0,base=0;for(uint32_t row=0;row<3;++row){scale+=shadow_matrices[i][row*4+axis]*shadow_matrices[i][row*4+axis];base+=shadow_matrices[0][row*4+axis]*shadow_matrices[0][row*4+axis];}cs[264+i*4+axis]=(base>1e-15f?std::sqrt(scale/base):1.f)+i*.3f;cs[264+i*4+axis]*=i<4?3.f:i<5?2.f:1.f;}}
    cs[256]=0;for(uint32_t i=1;i<8;++i)cs[256+i]=i<=shadow_count?shadow_splits[i-1]:1e38f;cs[296]=1.f/shadow_resolution;cs[297]=shadow_bias;auto* integers=reinterpret_cast<uint32_t*>(cs);integers[298]=shadow_count;integers[299]=scheduled_shadows?shadow_valid_mask&shadow_image_mask:(1u<<shadow_count)-1;
    if(shadow_pass_constants_provided){std::memcpy(cs,shadow_pass_constants.data(),1200);integers[299]=scheduled_shadows?shadow_valid_mask&shadow_image_mask:(1u<<shadow_count)-1;}
    std::memcpy(transparency.shadow_constants[slot_index].mapped,local,1200);
    for(auto* b:{&transparency.shadow_constants[slot_index]})check(vmaFlushAllocation(allocator,b->memory,0,VK_WHOLE_SIZE),"flush copied transparency data");
    // The copies were recorded on a worker into a secondary when start_csm_copies ran (C1); execute it in place.
    if(csm_copy_pending){csm_copy_pending=false;csm_job.wait();vkCmdExecuteCommands(cmd,1,&csm_commands[slot_index]);return;}
    if(csm_alias || (scheduled_shadows && !shadow_update_mask))return;
    record_csm_copies(cmd);
}
// The cascade-to-CSM copies, unchanged in content and order. vkCmdCopyImage of the depth cascades costs the driver
// about 0.3 ms of CPU, so start_csm_copies records them on a worker as soon as the cascade set is known.
void record_csm_copies(VkCommandBuffer cmd){
    // The same transitions as before, batched: one barrier call into the copies and one out (C1: the separate calls
    // cost the recording thread about 0.3 ms). The images are distinct, so batching changes no dependency.
    auto image_barrier=[](VkImage image,VkImageLayout from,VkImageLayout to,VkPipelineStageFlags2 src,VkAccessFlags2 src_access,VkPipelineStageFlags2 dst,VkAccessFlags2 dst_access,uint32_t layers){
        VkImageMemoryBarrier2 b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};b.srcStageMask=src;b.srcAccessMask=src_access;b.dstStageMask=dst;b.dstAccessMask=dst_access;b.oldLayout=from;b.newLayout=to;
        b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;b.image=image;b.subresourceRange={VK_IMAGE_ASPECT_DEPTH_BIT,0,1,0,layers};return b;};
    auto submit_barriers=[&](const std::vector<VkImageMemoryBarrier2>& list){VkDependencyInfo dependency{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};dependency.imageMemoryBarrierCount=uint32_t(list.size());dependency.pImageMemoryBarriers=list.data();vkCmdPipelineBarrier2(cmd,&dependency);};
    constexpr VkPipelineStageFlags2 readers=VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT|VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT;
    std::vector<VkImageMemoryBarrier2> into{image_barrier(transparency.csm.handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,readers,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,8)},
        out{image_barrier(transparency.csm.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,readers,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,8)};
    std::vector<uint32_t> copied;
    for(uint32_t i=0;i<shadow_count;++i){if(scheduled_shadows && !(shadow_update_mask&(1u<<i)))continue;copied.push_back(i);auto handle=shadow_images[i].handle;
        into.push_back(image_barrier(handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,1));
        out.push_back(image_barrier(handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,1));}
    submit_barriers(into);
    for(uint32_t i:copied){VkImageCopy c{};c.srcSubresource={VK_IMAGE_ASPECT_DEPTH_BIT,0,0,1};c.dstSubresource={VK_IMAGE_ASPECT_DEPTH_BIT,0,i,1};c.extent={shadow_resolution,shadow_resolution,1};vkCmdCopyImage(cmd,shadow_images[i].handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,transparency.csm.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&c);}
    submit_barriers(out);
}
void start_csm_copies(){
    csm_job.join();csm_copy_pending=false; // an aborted frame can leave one behind
    if(csm_alias || (scheduled_shadows && !shadow_update_mask))return;
    auto& pool=csm_pools[slot_index];
    if(!pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=queue_family;check(vkCreateCommandPool(device,&info,nullptr,&pool),"create frame-owned CSM pool");}
    // This slot's previous frame has completed, as for the spot and main pools.
    check(vkResetCommandPool(device,pool,0),"reset completed CSM pool");
    if(!csm_commands[slot_index]){VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_SECONDARY;allocation.commandBufferCount=1;check(vkAllocateCommandBuffers(device,&allocation,&csm_commands[slot_index]),"allocate CSM secondary");}
    VkCommandBuffer command=csm_commands[slot_index];
    sevk_jobs::shared().submit(csm_job,sevk_jobs::Cascade,sevk_jobs::Priority::High,[this,command]{
        VkCommandBufferInheritanceInfo inheritance{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO};
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;begin.pInheritanceInfo=&inheritance;
        check(vkBeginCommandBuffer(command,&begin),"begin CSM secondary");record_csm_copies(command);check(vkEndCommandBuffer(command),"end CSM secondary");});
    csm_copy_pending=true;
}
void init_transparency(uint32_t id,const void* vertex,uint64_t vb,const void* pixel,uint64_t pb){
    bool ldr=id>=100 && id<132;if(ldr)id=id-100+20;
    if(recording || (id>9 && id!=10 && (id<20||id>=52) && (id<60||id>=70)))throw std::runtime_error("invalid transparency pipeline/state");wait(next_completion);init_world_layouts();
    if(!transparency.layout){
        std::vector<VkDescriptorSetLayoutBinding> bindings;
        auto add=[&](uint32_t b,VkDescriptorType t){bindings.push_back({b,t,1,VK_SHADER_STAGE_VERTEX_BIT|VK_SHADER_STAGE_FRAGMENT_BIT,nullptr});};
        for(uint32_t b:{0u,1u,4u})add(b,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);for(uint32_t b:{2u,3u})add(b,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);
        for(uint32_t b:{128u,129u,130u,139u,143u,144u,145u,156u})add(b,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE);
        for(uint32_t b:{256u,257u,258u,259u,271u})add(b,VK_DESCRIPTOR_TYPE_SAMPLER);
        VkDescriptorSetLayoutCreateInfo l{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};l.bindingCount=uint32_t(bindings.size());l.pBindings=bindings.data();check(vkCreateDescriptorSetLayout(device,&l,nullptr,&transparency.layout),"glass descriptor layout");transparency.pipeline_layout=world_pipeline_layout(transparency.layout);
        VkSamplerCreateInfo sample{VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO};sample.magFilter=sample.minFilter=VK_FILTER_NEAREST;sample.mipmapMode=VK_SAMPLER_MIPMAP_MODE_NEAREST;sample.addressModeU=sample.addressModeV=sample.addressModeW=VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;check(vkCreateSampler(device,&sample,nullptr,&transparency.point_sampler),"point depth comparison sampler");
        VkDescriptorSetLayoutBinding resolve[]{{128,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr},{129,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,1,VK_SHADER_STAGE_FRAGMENT_BIT,nullptr}};l.bindingCount=2;l.pBindings=resolve;check(vkCreateDescriptorSetLayout(device,&l,nullptr,&transparency.resolve_layout),"OIT resolve descriptors");transparency.resolve_pipeline_layout=world_pipeline_layout(transparency.resolve_layout);
        transparency.csm=make_image(1024,1024,VK_FORMAT_D32_SFLOAT,VK_IMAGE_USAGE_TRANSFER_DST_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_DEPTH_BIT,1,8,true);
        immediate([&](VkCommandBuffer c){barrier(c,transparency.csm.handle,VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_NONE,0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,1,8);VkClearDepthStencilValue clear{1,0};VkImageSubresourceRange range{VK_IMAGE_ASPECT_DEPTH_BIT,0,1,0,8};vkCmdClearDepthStencilImage(c,transparency.csm.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,&clear,1,&range);barrier(c,transparency.csm.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT|VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,1,8);});
    }
    SpvReflectShaderModule vr{},pr{};VkShaderModule vs{},ps{};
    try{
        ps=world_shader(pixel,pb,VK_SHADER_STAGE_FRAGMENT_BIT,pr);
        if(id==10){
            if(pr.descriptor_binding_count!=2)throw std::runtime_error("OIT resolve contract changed");for(uint32_t i=0;i<2;++i){auto& b=pr.descriptor_bindings[i];if(b.set || b.count!=1 || (b.binding!=128 && b.binding!=129)||b.descriptor_type!=SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE || b.image.dim!=SpvDim2D || b.image.arrayed || b.image.ms)throw std::runtime_error("invalid OIT resolve descriptor");}
            hdr_pipeline_pair(transparency.resolve,transparency.other_hdr_resolve,[&](VkFormat format){return world_graphics(world.fullscreen,"__vertex_shader",ps,"__pixel_shader",transparency.resolve_pipeline_layout,{{0,24,VK_VERTEX_INPUT_RATE_VERTEX}},world.fullscreen_attributes,&format,1,false,false,false,false,2);});
        }else if(id>=20 && id<52){
            vs=world_shader(vertex,vb,VK_SHADER_STAGE_VERTEX_BIT,vr);
            if(!transparency.billboard_layout){std::vector<VkDescriptorSetLayoutBinding> b;auto add=[&](uint32_t binding,VkDescriptorType t){b.push_back({binding,t,1,VK_SHADER_STAGE_VERTEX_BIT|VK_SHADER_STAGE_FRAGMENT_BIT,nullptr});};for(uint32_t n:{0u,2u,4u})add(n,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);for(uint32_t n:{128u,129u,139u,144u})add(n,VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE);add(158,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);for(uint32_t n:{258u,259u,271u})add(n,VK_DESCRIPTOR_TYPE_SAMPLER);VkDescriptorSetLayoutCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO};info.bindingCount=uint32_t(b.size());info.pBindings=b.data();check(vkCreateDescriptorSetLayout(device,&info,nullptr,&transparency.billboard_layout),"billboard layout");transparency.billboard_pipeline_layout=world_pipeline_layout(transparency.billboard_layout);const uint32_t indices[]{0,1,2,0,2,3};transparency.billboard_indices=make_buffer(24,VK_BUFFER_USAGE_INDEX_BUFFER_BIT,true);std::memcpy(transparency.billboard_indices.mapped,indices,24);check(vmaFlushAllocation(allocator,transparency.billboard_indices.memory,0,24),"billboard indices");}
            for(auto* m:{&vr,&pr})for(uint32_t i=0;i<m->descriptor_binding_count;++i){auto& b=m->descriptor_bindings[i];bool cb=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER&&((b.binding==0&&b.block.size==1280)||(b.binding==2&&b.block.size==2048)||(b.binding==4&&b.block.size==1200));bool image=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE&&(b.binding==128||b.binding==129||b.binding==139||b.binding==144)&&!b.image.ms&&b.image.dim==(b.binding==139?SpvDimCube:SpvDim2D)&&b.image.arrayed==(b.binding==144);bool storage=b.binding==158&&b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_BUFFER;bool sampler=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER&&(b.binding==258||b.binding==259||b.binding==271);if(b.set||b.count!=1||!(cb||image||storage||sampler))throw std::runtime_error("unsupported billboard descriptor");}
            auto attributes=billboard_attributes(vr);bool additive=((id-20)&8)!=0;
            auto build_depth=[&](VkFormat format,bool depth_test){return build_billboard_pipeline(vs,ps,transparency.billboard_pipeline_layout,attributes,id-20,ldr,format,depth_test);};
            auto build=[&](VkFormat format){return build_depth(format,true);};
            if(!ldr && additive){hdr_pipeline_pair(transparency.billboards[id-20],transparency.other_hdr_billboards[id-20],build);
                hdr_pipeline_pair(transparency.top_billboards[id-20],transparency.other_hdr_top_billboards[id-20],[&](VkFormat format){return build_depth(format,false);});}
            else{auto pipeline=build(ldr?VK_FORMAT_R8G8B8A8_SRGB:VK_FORMAT_R16G16B16A16_SFLOAT);auto& destination=ldr?transparency.ldr_billboards[id-20]:transparency.billboards[id-20];if(destination)vkDestroyPipeline(device,destination,nullptr);destination=pipeline;}
            if(ldr){auto& output=transparency.output_billboards[id-20];if(output.pipeline)vkDestroyPipeline(device,output.pipeline,nullptr);if(output.ldr_hdr)vkDestroyPipeline(device,output.ldr_hdr,nullptr);if(output.vs)vkDestroyShaderModule(device,output.vs,nullptr);if(output.ps)vkDestroyShaderModule(device,output.ps,nullptr);output={};output.vs=vs;output.ps=ps;output.attributes=attributes;vs=ps=VK_NULL_HANDLE;}
        }else{
            bool for_decals=id>=60;if(for_decals)id-=60;vs=world_shader(vertex,vb,VK_SHADER_STAGE_VERTEX_BIT,vr);uint32_t object_bytes=id%5==1?3968:128;
            for(auto* m:{&vr,&pr})for(uint32_t i=0;i<m->descriptor_binding_count;++i){auto& b=m->descriptor_bindings[i];bool cb=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER && ((b.binding==0 && b.block.size==1280)||(b.binding==1 && b.block.size==64)||(b.binding==2 && b.block.size==object_bytes)||(b.binding==3 && b.block.size==96)||(b.binding==4 && b.block.size==1200));bool image=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE && (b.binding==128||b.binding==129||b.binding==130||b.binding==139||b.binding==143||b.binding==144||b.binding==145||b.binding==156) && !b.image.ms && b.image.dim==(b.binding==139||b.binding==145?SpvDimCube:SpvDim2D) && b.image.arrayed==(b.binding==144);bool sample=b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER && (b.binding==256||b.binding==257||b.binding==258||b.binding==259||b.binding==271);if(b.set || b.count!=1 || !(cb||image||sample))throw std::runtime_error("unsupported glass descriptor "+std::to_string(b.binding));}
            VkPipeline pipeline{},culled{},old{};build_glass_pipelines(id,for_decals,vs,vr,ps,pr,transparency.pipeline_layout,pipeline,culled,old);uint32_t type=id%5;
            auto& target=for_decals?transparency.glass_depth[id]:transparency.glass[id];auto& back=for_decals?transparency.glass_depth_culled[id]:transparency.glass_culled[id];
            if(target.handle)vkDestroyPipeline(device,target.handle,nullptr);if(back.handle)vkDestroyPipeline(device,back.handle,nullptr);target={pipeline,object_bytes,type};back={culled,object_bytes,type};
            if(for_decals){auto& dest=transparency.glass_depth_old[id];if(dest.handle)vkDestroyPipeline(device,dest.handle,nullptr);dest={old,object_bytes,type};}
        }
        if(vr._internal)spvReflectDestroyShaderModule(&vr);spvReflectDestroyShaderModule(&pr);if(vs)vkDestroyShaderModule(device,vs,nullptr);vkDestroyShaderModule(device,ps,nullptr);
    }catch(...){if(vr._internal)spvReflectDestroyShaderModule(&vr);if(pr._internal)spvReflectDestroyShaderModule(&pr);if(vs)vkDestroyShaderModule(device,vs,nullptr);if(ps)vkDestroyShaderModule(device,ps,nullptr);throw;}
}
// Stock glass/holo vertex streams and raster state, shared by the stock pipelines and owner generations.
void build_glass_pipelines(uint32_t id,bool for_decals,VkShaderModule vs,const SpvReflectShaderModule& vr,VkShaderModule ps,const SpvReflectShaderModule& pr,VkPipelineLayout layout,VkPipeline& pipeline,VkPipeline& culled,VkPipeline& old){
            uint32_t type=id%5;bool voxel=false,valid=true;std::vector<VkVertexInputBindingDescription> bindings{{0,sizeof(SevkWorldVertex),VK_VERTEX_INPUT_RATE_VERTEX}};if(type>=2)bindings.push_back({1,64,VK_VERTEX_INPUT_RATE_INSTANCE});std::vector<VkVertexInputAttributeDescription> attributes;
        for(uint32_t i=0;i<vr.input_variable_count;++i){auto& v=*vr.input_variables[i];if(v.decoration_flags&SPV_REFLECT_DECORATION_BUILT_IN)continue;
            std::string name=v.name?v.name:"";name=name.substr(name.find_last_of('.')+1);uint32_t offset{},binding{};VkFormat format{};
            // DXC names entry inputs by their HLSL semantic; the authenticated
            // source layout chooses the meaning of each instance TEXCOORD.
            if(name=="POSITION0")name="position";else if(name=="NORMAL0")name="normal";else if(name=="TANGENT0")name="tangent4";
            else if(name=="BLENDWEIGHT0")name="blend_weights";else if(name=="BLENDINDICES0")name="blend_indices";
            else if(name.rfind("TEXCOORD",0)==0){int tc=std::stoi(name.substr(8));
                if(tc==0)name="texcoord0";
                else if(type==2 && tc<=3)name="matrix_row"+std::to_string(tc-1);
                else if(type==2 && tc==4)name="colormask";
                else if(type>=3 && tc<=8)name="packed_bone"+std::to_string(tc-1);
                else if(type>=3 && tc==9)name="cube_transformation";
                else if(type>=3 && tc==10)name="colormask";}
            if(voxel){if(name=="position"){format=VK_FORMAT_R32G32B32_SFLOAT;offset=0;}else if(name=="MATERIAL0" || name=="material"){format=VK_FORMAT_R8G8B8A8_SINT;offset=12;}else if(name=="normal"){format=VK_FORMAT_R16G16_UINT;offset=16;}else if(name=="COLORSHIFT0" || name=="colorshift"){format=VK_FORMAT_R8G8B8A8_SINT;offset=20;}else throw std::runtime_error("unsupported voxel input "+name);}
            else if(name=="position"){format=VK_FORMAT_R32G32B32A32_SFLOAT;offset=0;}
            else if(name=="normal"){format=VK_FORMAT_R32G32_UINT;offset=16;}
            else if(name=="tangent4"){format=VK_FORMAT_R32G32B32A32_SFLOAT;offset=24;}
            else if(name=="texcoord0"){format=VK_FORMAT_R32G32_SFLOAT;offset=40;}
            else if(name=="blend_weights"){format=VK_FORMAT_R32G32B32A32_SFLOAT;offset=48;}
            else if(name=="blend_indices"){format=VK_FORMAT_R32G32B32A32_UINT;offset=64;}
            else if(name.rfind("matrix_row",0)==0 && name.size()==11 && name.back()>='0' && name.back()<='2'){format=VK_FORMAT_R32G32B32A32_SFLOAT;binding=1;offset=(name.back()-'0')*16;}
            else if(name=="colormask"){format=VK_FORMAT_R32G32B32A32_SFLOAT;binding=1;offset=48;}
            else if(name=="cube_transformation"){format=VK_FORMAT_R32G32B32A32_SFLOAT;binding=1;offset=32;}
            else if(name.rfind("packed_bone",0)==0 && name.size()==12 && name.back()>='0' && name.back()<='7'){format=VK_FORMAT_R8G8B8A8_UNORM;binding=1;offset=(name.back()-'0')*4;}
            else {throw std::runtime_error("world pipeline "+std::to_string(id)+" unsupported vertex input "+name);}
            if(binding==1 && type<2)valid=false;attributes.push_back({v.location,binding,format,offset});}

            if(!valid || vr.push_constant_block_count || pr.push_constant_block_count)throw std::runtime_error("unsupported glass input contract");
            VkFormat formats[]{VK_FORMAT_R16G16B16A16_SFLOAT,VK_FORMAT_R16_SFLOAT};
            auto build=[&](VkCullModeFlags cull){return world_graphics(vs,"__vertex_shader",ps,"__pixel_shader",layout,bindings,attributes,for_decals?&stock_formats[1]:formats,for_decals?1:2,true,false,false,false,for_decals?0:3,!for_decals,{},false,false,false,false,cull,VK_FRONT_FACE_CLOCKWISE);};
            pipeline=build(VK_CULL_MODE_NONE);
            try{culled=build(VK_CULL_MODE_BACK_BIT);
                // OLD glass depth disables PS and leaves the normal copy intact.
                if(for_decals)old=world_graphics(vs,"__vertex_shader",VK_NULL_HANDLE,nullptr,layout,bindings,attributes,nullptr,0,true,false,false,false,0,false,{},false,false,false,false,VK_CULL_MODE_BACK_BIT,VK_FRONT_FACE_CLOCKWISE);
            }catch(...){vkDestroyPipeline(device,pipeline,nullptr);if(culled)vkDestroyPipeline(device,culled,nullptr);pipeline=culled=VK_NULL_HANDLE;throw;}
}
std::vector<VkVertexInputAttributeDescription> billboard_attributes(const SpvReflectShaderModule& vr){
    std::vector<VkVertexInputAttributeDescription> attributes;for(uint32_t i=0;i<vr.input_variable_count;++i){auto& v=*vr.input_variables[i];if(v.decoration_flags&SPV_REFLECT_DECORATION_BUILT_IN)continue;std::string name=v.name?v.name:"";bool position=name.find("POSITION")!=std::string::npos;if(!position&&name.find("TEXCOORD")==std::string::npos)throw std::runtime_error("unsupported billboard input");attributes.push_back({v.location,0,position?VK_FORMAT_R32G32B32_SFLOAT:VK_FORMAT_R32G32_SFLOAT,position?0u:12u});}
    return attributes;
}
// Stock billboard raster state for variant k; ldr selects the premultiplied LDR/PostPP blend.
// Keen's billboard rasterizer disables depth clipping. RHF draws on the near plane; clamp preserves it through camera/float rounding.
VkPipeline build_billboard_pipeline(VkShaderModule vs,VkShaderModule ps,VkPipelineLayout layout,const std::vector<VkVertexInputAttributeDescription>& attributes,uint32_t k,bool ldr,VkFormat format,bool depth_test=true){
    bool additive=(k&8)!=0;VkFormat formats[]{format,VK_FORMAT_R16_SFLOAT};
    return world_graphics(vs,"__vertex_shader",ps,"__pixel_shader",layout,{{0,20,VK_VERTEX_INPUT_RATE_VERTEX}},attributes,formats,ldr?1:additive?1:2,depth_test,false,!ldr && additive,false,ldr?5:additive?0:3,true,VK_NULL_HANDLE,false,false,false,false,VK_CULL_MODE_NONE,VK_FRONT_FACE_COUNTER_CLOCKWISE,VK_COMPARE_OP_GREATER_OR_EQUAL,true);
}
void queue_transparency(const SevkTransparentDraw* draws,uint32_t count){
    if(recording || count>8192 || (!draws && count))throw std::runtime_error("invalid copied transparency batch");std::vector<TransparentDraw> copy;copy.reserve(count);uint64_t bytes=0;
    for(uint32_t i=0;i<count;++i){const auto& d=draws[i];const auto& g=d.geometry;
        if(g.size!=sizeof(d)||g.pipeline>9||!transparency.glass[g.pipeline].handle||g.object_bytes!=transparency.glass[g.pipeline].object_bytes||!g.object_constants||!g.instance_count||g.instance_count>1000000||!world.meshes.count(g.mesh)||!textures.count(g.color)||!textures.count(g.normal))throw std::runtime_error("invalid glass draw/resources/constants");
        bool instanced=g.pipeline%5>=2;if(instanced?!g.instances:g.instance_count!=1)throw std::runtime_error("invalid glass instance stream");bytes+=g.object_bytes+(instanced?uint64_t(g.instance_count)*64:0);if(bytes>256*1024*1024)throw std::runtime_error("transparency batch exceeds memory budget");
        
        TransparentDraw own{};own.packet=d;auto* object=static_cast<const uint8_t*>(g.object_constants);own.object.assign(object,object+g.object_bytes);if(instanced){auto* p=static_cast<const uint8_t*>(g.instances);own.instances.assign(p,p+uint64_t(g.instance_count)*64);}own.packet.geometry.object_constants=own.packet.geometry.instances=nullptr;copy.push_back(std::move(own));
    }transparency.draws=std::move(copy);
}
void transparency_targets(){
    if(transparency.width==extent.width && transparency.height==extent.height)return;retire_image(transparency.accum);retire_image(transparency.coverage);
    transparency.accum=make_image(extent.width,extent.height,VK_FORMAT_R16G16B16A16_SFLOAT,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
    transparency.coverage=make_image(extent.width,extent.height,VK_FORMAT_R16_SFLOAT,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_COLOR_BIT);for(auto& image:transparency.glass_layers){retire_image(image);image=make_image(extent.width,extent.height,VK_FORMAT_D32_SFLOAT,VK_IMAGE_USAGE_TRANSFER_DST_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_DEPTH_BIT);}transparency.layers_initialized[0]=transparency.layers_initialized[1]=false;transparency.width=extent.width;transparency.height=extent.height;transparency.initialized=false;
}
void render_transparency(VkCommandBuffer cmd,WorldSlot& slot){
    if(transparency.draws.empty() && transparency.billboard_draws.empty() && !particles.queued)return;if(!transparency.resolve)throw std::runtime_error("OIT resolve is unavailable");transparency_targets();
    auto& objects=transparency.objects[slot_index];auto& mats=transparency.materials[slot_index];auto& instances=transparency.instances[slot_index];
    std::vector<uint32_t> offsets,ioffsets;uint64_t ob=0,ib=0;for(auto& d:transparency.draws){offsets.push_back(uint32_t(ob));ioffsets.push_back(uint32_t(ib));ob+=world_align(d.object.size());ib+=d.instances.size();}
    world_buffer(objects,std::max(ob,uint64_t(3968)),VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);world_buffer(mats,std::max(world_align(96)*transparency.draws.size(),VkDeviceSize(96)),VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);world_buffer(instances,std::max(ib,uint64_t(64)),VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
    for(uint32_t i=0;i<transparency.draws.size();++i){auto& d=transparency.draws[i];std::memcpy(static_cast<uint8_t*>(objects.mapped)+offsets[i],d.object.data(),d.object.size());std::memcpy(static_cast<uint8_t*>(mats.mapped)+world_align(96)*i,d.packet.material,96);if(!d.instances.empty())std::memcpy(static_cast<uint8_t*>(instances.mapped)+ioffsets[i],d.instances.data(),d.instances.size());}
    for(auto* b:{&objects,&mats,&instances})check(vmaFlushAllocation(allocator,b->memory,0,VK_WHOLE_SIZE),"flush copied transparency data");
    prepare_particles(cmd,slot);prepare_billboards();render_billboards(cmd,slot,0);
    std::array<Image*,2> images{&transparency.accum,&transparency.coverage};std::array<VkRenderingAttachmentInfo,2> colors{};
    for(uint32_t i=0;i<2;++i){barrier(cmd,images[i]->handle,transparency.initialized?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,transparency.initialized?VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT:VK_PIPELINE_STAGE_2_NONE,transparency.initialized?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);colors[i].sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;colors[i].imageView=images[i]->view;colors[i].imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;colors[i].loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;colors[i].storeOp=VK_ATTACHMENT_STORE_OP_STORE;colors[i].clearValue.color.float32[0]=i==1?1.f:0.f;}
    barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT);
    VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};depth.imageView=world.gbuffer[3].view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;depth.storeOp=VK_ATTACHMENT_STORE_OP_NONE;VkRenderingInfo rendering{VK_STRUCTURE_TYPE_RENDERING_INFO};rendering.renderArea={{0,0},extent};rendering.layerCount=1;rendering.colorAttachmentCount=2;rendering.pColorAttachments=colors.data();rendering.pDepthAttachment=&depth;vkCmdBeginRendering(cmd,&rendering);world_viewport(cmd,extent.width,extent.height);
    auto draw_glass=[&](bool old_source){for(uint32_t i=0;i<transparency.draws.size();++i){auto& d=transparency.draws[i];auto& g=d.packet.geometry;if(((g.flags&2)!=0)!=old_source)continue;auto& p=(old_source||(g.flags&1))?transparency.glass_culled[g.pipeline]:transparency.glass[g.pipeline];vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,p.handle);
        if(!bind_glass_owner(cmd,slot,2305+2*g.pipeline,g,offsets[i],uint32_t(world_align(96)*i))){auto set=world_set(slot,transparency.layout);world_write_buffer(set,0,slot.frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,1,slot.projections,64,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,2,objects,g.object_bytes,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);world_write_buffer(set,3,mats,96,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);world_write_buffer(set,4,transparency.shadow_constants[slot_index],1200,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);
        world_write_image(set,128,model_texture_view(g.color));world_write_image(set,129,model_texture_view(g.normal));world_write_image(set,130,model_texture_view(g.color));world_write_image(set,139,probes.ready?probes.final[0].image.view:world.ambient.view);world_write_image(set,145,probes.ready?probes.final[1].image.view:world.ambient.view);world_write_image(set,143,textures.at(probes.ready?probes.config.brdf:0).image.view);world_write_image(set,144,transparency.csm.view);world_write_image(set,156,stock.dither.view);for(uint32_t b:{256u,258u,259u})world_write_image(set,b,{},standard_sampler(b),true);world_write_image(set,271,{},shadow_sampler,true);
        uint32_t dynamic[]{offsets[i],uint32_t(world_align(96)*i)};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,transparency.pipeline_layout,0,1,&set,2,dynamic);}
        auto& mesh=world.meshes.at(g.mesh);VkBuffer buffers[]{mesh.vertices.handle,instances.handle};VkDeviceSize offs[]{mesh.vertex_offset,ioffsets[i]};vkCmdBindVertexBuffers(cmd,0,g.pipeline%5>=2?2:1,buffers,offs);vkCmdBindIndexBuffer(cmd,mesh.indices.handle,mesh.index_offset,VK_INDEX_TYPE_UINT32);vkCmdDrawIndexed(cmd,mesh.index_count,g.instance_count,0,0,0);++transparency.stats.glass_draws;transparency.stats.instances+=g.instance_count;
    }};
    // Match the stock OIT submission order. FP16 accumulation is rounded after
    // each draw, so interleaving source families changes the resolved radiance.
    frame_mark("billboards");render_billboards(cmd,slot,1,true);frame_mark("particles");render_particles(cmd,slot);vkCmdEndRendering(cmd);
    for(bool old_source:{true,false}){
        bool any=false;for(auto& d:transparency.draws)if(((d.packet.geometry.flags&2)!=0)==old_source)any=true;if(!any)continue;
        for(uint32_t i=0;i<2;++i){colors[i].loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;barrier(cmd,images[i]->handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);}
        vkCmdBeginRendering(cmd,&rendering);draw_glass(old_source);vkCmdEndRendering(cmd);
        barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        render_glass_decal_layers(cmd,slot,offsets,ioffsets,!old_source);
        barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    }
    barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    for(auto* image:images)barrier(cmd,image->handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    barrier(cmd,world.hdr.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
    VkRenderingAttachmentInfo hdr{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};hdr.imageView=world.hdr.view;hdr.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;hdr.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;hdr.storeOp=VK_ATTACHMENT_STORE_OP_STORE;rendering.colorAttachmentCount=1;rendering.pColorAttachments=&hdr;rendering.pDepthAttachment=nullptr;vkCmdBeginRendering(cmd,&rendering);auto set=world_set(slot,transparency.resolve_layout);
    if(!post.oit.generation){world_write_image(set,128,transparency.accum.view);world_write_image(set,129,transparency.coverage.view);}
    else for(auto [binding,type]:post.oit.bindings){auto catalog=std::find_if(post.oit.catalog.begin(),post.oit.catalog.end(),[&](auto r){return r.binding==binding;});if(catalog!=post.oit.catalog.end())write_stage_catalog(set,2048,*catalog);
        else if(type==VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER){if(binding==6)write_stage_extras(set,2048);else world_write_buffer(set,binding,slot.frame,1280,type);}
        else if(type==VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE)world_write_image(set,binding,binding==128?transparency.accum.view:transparency.coverage.view);
        else world_write_image(set,binding,{},environment_generation_sampler(binding),true);
    }
    post_note_execution(2048);vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,transparency.resolve);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,transparency.resolve_pipeline_layout,0,1,&set,0,nullptr);VkDeviceSize zero=0;vkCmdBindVertexBuffers(cmd,0,1,&world.quad.handle,&zero);world_viewport(cmd,extent.width,extent.height);vkCmdDraw(cmd,3,1,0,0);vkCmdEndRendering(cmd);render_billboards(cmd,slot,2);transparency.initialized=true;++transparency.stats.frames;++transparency.stats.resolves;
}
// HdrRender's DX11 BillboardIntensityScalePatch on Vulkan: emissive LDR billboards (flag 32: ColorIntensity > 1)
// scale by LdrIntensity while the display tenant grades, and PostPP billboards (Rich HUD) take the presented HUD's
// paper-white expand, the same math as sprite_ps, since they draw onto the swapchain after compose.
void billboard_hdr_lift(const SevkBillboardDraw& d,float* color,bool emissive,bool ui){
    if(emissive&&(d.flags&32u)){for(int c=0;c<3;++c)color[c]*=hdr_ldr_intensity;return;}
    if(!ui||d.bucket!=4)return;
    float a=color[3];if(a<=1e-5f)return;
    for(int c=0;c<3;++c){float n=std::clamp(color[c]/a,0.f,1.f);float contrasted=std::pow(n,1.f+hdr_ui[1]);
        color[c]=std::min(contrasted/std::max(1.f-contrasted*hdr_ui[1],1e-3f)*hdr_ui[0],hdr_ui[2])*a;}
}
void prepare_billboards(){
    uint32_t count=uint32_t(transparency.billboard_draws.size());if(!count)return;
    bool emissive=hdr_ldr_intensity>1.f&&display_tenant(),ui=hdr_active&&hdr_ui[0]>0.f,hdr_billboards=emissive||ui;auto& vertices=transparency.billboard_vertices[slot_index];auto& data=transparency.billboard_data[slot_index];auto& projections=transparency.billboard_projections[slot_index];world_buffer(vertices,uint64_t(count)*80,VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);world_buffer(data,uint64_t(count)*48,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);world_buffer(projections,2048,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);std::memcpy(projections.mapped,transparency.custom_projections,2048);for(uint32_t i=0;i<count;++i){auto& d=transparency.billboard_draws[i];std::memcpy(static_cast<uint8_t*>(vertices.mapped)+i*80,d.vertices,80);std::memcpy(static_cast<uint8_t*>(data.mapped)+i*48,d.data,48);
        if(hdr_billboards)billboard_hdr_lift(d,reinterpret_cast<float*>(static_cast<uint8_t*>(data.mapped)+i*48),emissive,ui);}for(auto* b:{&vertices,&data,&projections})check(vmaFlushAllocation(allocator,b->memory,0,VK_WHOLE_SIZE),"flush copied billboard streams");
}
// PostPP belongs to the final displayed frame, after temporal upscale. Keep its
// pixels out of reconstruction/FG history and reuse this path on extra presents.
bool has_output_billboards(){for(const auto& d:transparency.billboard_draws)if(d.bucket==4)return true;return false;}
VkPipeline output_billboard_pipeline(uint32_t index){
    auto& p=transparency.output_billboards[index];
    if(p.pipeline && p.format==color_format)return p.pipeline;
    if(!p.vs||!p.ps)throw std::runtime_error("PostPP output shader unavailable");
    if(p.pipeline){wait(next_completion);vkDestroyPipeline(device,p.pipeline,nullptr);p.pipeline={};}
    p.pipeline=build_billboard_pipeline(p.vs,p.ps,p.layout?p.layout:transparency.billboard_pipeline_layout,p.attributes,index,true,color_format);p.format=color_format;return p.pipeline;
}
// LDR billboards under HDR display tenancy draw linear color into the FP16 graded image; same LDR modules.
VkPipeline ldr_hdr_billboard_pipeline(uint32_t index){
    auto& p=transparency.output_billboards[index];if(p.ldr_hdr)return p.ldr_hdr;
    if(!p.vs||!p.ps)throw std::runtime_error("LDR billboard shader unavailable");
    p.ldr_hdr=build_billboard_pipeline(p.vs,p.ps,p.layout?p.layout:transparency.billboard_pipeline_layout,p.attributes,index,true,VK_FORMAT_R16G16B16A16_SFLOAT);return p.ldr_hdr;
}
void prepare_output_billboard_depth(VkCommandBuffer cmd){
    // compose_world already resamples scene depth into the output attachment.
    // Snapshot that attachment so soft billboards sample output pixel coordinates
    // while depth testing against the same values, including at DLSS subresolution.
    vkCmdEndRendering(cmd);
    auto& t=transparency;
    if(!t.output_depth.handle||t.output_width!=extent.width||t.output_height!=extent.height){retire_image(t.output_depth);t.output_depth=make_image(extent.width,extent.height,VK_FORMAT_D32_SFLOAT,VK_IMAGE_USAGE_TRANSFER_DST_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_DEPTH_BIT);t.output_width=extent.width;t.output_height=extent.height;t.output_depth_ready=false;}
    barrier(cmd,depth.handle,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
    barrier(cmd,t.output_depth.handle,t.output_depth_ready?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,t.output_depth_ready?VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT:VK_PIPELINE_STAGE_2_NONE,t.output_depth_ready?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
    VkImageCopy region{};region.srcSubresource=region.dstSubresource={VK_IMAGE_ASPECT_DEPTH_BIT,0,0,1};region.extent={extent.width,extent.height,1};vkCmdCopyImage(cmd,depth.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,t.output_depth.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&region);
    barrier(cmd,t.output_depth.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    barrier(cmd,depth.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);t.output_depth_ready=true;
}
void draw_billboard_packets(VkCommandBuffer cmd,WorldSlot& slot,uint32_t bucket,bool in_oit,bool output){
    world_viewport(cmd,extent.width,extent.height);VkDeviceSize zero=0;vkCmdBindVertexBuffers(cmd,0,1,&transparency.billboard_vertices[slot_index].handle,&zero);vkCmdBindIndexBuffer(cmd,transparency.billboard_indices.handle,0,VK_INDEX_TYPE_UINT32);
    for(uint32_t i=0;i<transparency.billboard_draws.size();++i){auto& d=transparency.billboard_draws[i];if(d.bucket!=bucket)continue;uint32_t pipeline=(d.flags&7)+(in_oit?0:8)+(d.flags&16);
        // Stock RenderAdditiveTop ignores depth and passes a null depth SRV:
        // its soft-particle fade is one. Use the unsoftened stock variant.
        if(bucket==2)pipeline&=~2u;if(!transparency.billboards[pipeline])throw std::runtime_error("billboard pipeline unavailable");auto* owner=billboard_generation(pipeline);auto set=world_set(slot,owner?owner->layout:transparency.billboard_layout);if(owner)write_billboard_owner(set,slot,*owner,d,output);else{world_write_buffer(set,0,output?jitter_unjittered_frame(slot):slot.frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,2,transparency.billboard_projections[slot_index],2048,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,4,transparency.shadow_constants[slot_index],1200,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,158,transparency.billboard_data[slot_index],transparency.billboard_data[slot_index].bytes,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);world_write_image(set,128,textures.at(d.texture).image.view);world_write_image(set,139,probes.ready?probes.final[0].image.view:world.ambient.view);world_write_image(set,144,transparency.csm.view);
        VkDescriptorImageInfo image{{},output?transparency.output_depth.view:world.gbuffer[3].view,output?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL};VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=129;w.descriptorCount=1;w.descriptorType=VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;w.pImageInfo=&image;vkUpdateDescriptorSets(device,1,&w,0,nullptr);for(uint32_t b:{258u,259u})world_write_image(set,b,{},standard_sampler(b),true);world_write_image(set,271,{},shadow_sampler,true);}vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,output?output_billboard_pipeline(pipeline):(bucket==2?transparency.top_billboards[pipeline]:bucket>=3?(post.output&&post.output->format==VK_FORMAT_R16G16B16A16_SFLOAT?ldr_hdr_billboard_pipeline(pipeline):transparency.ldr_billboards[pipeline]):transparency.billboards[pipeline]));vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,owner?owner->pipeline_layout:transparency.billboard_pipeline_layout,0,1,&set,0,nullptr);if(owner)billboard_note_execution(pipeline,output||bucket>=3);vkCmdDrawIndexed(cmd,6,1,0,i*4,0);++transparency.stats.billboard_draws;
    }
}
void render_output_billboards(VkCommandBuffer cmd,WorldSlot& slot){if(has_output_billboards())draw_billboard_packets(cmd,slot,4,false,true);}
void render_billboards(VkCommandBuffer cmd,WorldSlot& slot,uint32_t bucket,bool in_oit=false){
    bool any=false;for(auto& d:transparency.billboard_draws)if(d.bucket==bucket)any=true;if(!any)return;
    bool ldr=bucket>=3;Image& target=ldr?post.output->image:world.hdr;
    bool graded=ldr&&post.output->format==VK_FORMAT_R16G16B16A16_SFLOAT;
    if(ldr && !graded && transparency.ldr_image!=target.handle){retire_view(transparency.ldr_view);VkImageViewCreateInfo v{VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO};v.image=target.handle;v.viewType=VK_IMAGE_VIEW_TYPE_2D;v.format=VK_FORMAT_R8G8B8A8_SRGB;VkImageViewUsageCreateInfo usage{VK_STRUCTURE_TYPE_IMAGE_VIEW_USAGE_CREATE_INFO};usage.usage=VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;v.pNext=&usage;v.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};check(vkCreateImageView(device,&v,nullptr,&transparency.ldr_view),"create LDR billboard sRGB view");transparency.ldr_image=target.handle;}
    if(ldr)post_transition(cmd,*post.output,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL);
    if(!in_oit){barrier(cmd,target.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT);VkRenderingAttachmentInfo color{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};color.imageView=graded?post.output->image.view:ldr?transparency.ldr_view:world.hdr.view;color.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;color.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;color.storeOp=VK_ATTACHMENT_STORE_OP_STORE;VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};depth.imageView=world.gbuffer[3].view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;depth.storeOp=VK_ATTACHMENT_STORE_OP_NONE;VkRenderingInfo rendering{VK_STRUCTURE_TYPE_RENDERING_INFO};rendering.renderArea={{0,0},extent};rendering.layerCount=1;rendering.colorAttachmentCount=1;rendering.pColorAttachments=&color;rendering.pDepthAttachment=bucket==2?nullptr:&depth;vkCmdBeginRendering(cmd,&rendering);}
    draw_billboard_packets(cmd,slot,bucket,in_oit,false);
    if(!in_oit){vkCmdEndRendering(cmd);if(ldr)post_transition(cmd,*post.output,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);}
}
void cleanup_transparency(){for(auto* group:{&transparency.glass_culled,&transparency.glass_depth_culled,&transparency.glass_depth_old})for(auto& p:*group)if(p.handle)vkDestroyPipeline(device,p.handle,nullptr);for(auto& p:transparency.output_billboards){if(p.pipeline)vkDestroyPipeline(device,p.pipeline,nullptr);if(p.ldr_hdr)vkDestroyPipeline(device,p.ldr_hdr,nullptr);if(p.vs)vkDestroyShaderModule(device,p.vs,nullptr);if(p.ps)vkDestroyShaderModule(device,p.ps,nullptr);p={};}destroy_image(transparency.output_depth);transparency.output_width=transparency.output_height=0;transparency.output_depth_ready=false;for(auto& p:transparency.glass_depth)if(p.handle)vkDestroyPipeline(device,p.handle,nullptr);for(auto& image:transparency.glass_layers)destroy_image(image);if(transparency.point_sampler)vkDestroySampler(device,transparency.point_sampler,nullptr);
    if(transparency.ldr_view)vkDestroyImageView(device,transparency.ldr_view,nullptr);for(auto p:transparency.ldr_billboards)if(p)vkDestroyPipeline(device,p,nullptr);
    for(auto p:transparency.other_hdr_top_billboards)if(p)vkDestroyPipeline(device,p,nullptr);for(auto p:transparency.top_billboards)if(p)vkDestroyPipeline(device,p,nullptr);for(auto p:transparency.other_hdr_billboards)if(p)vkDestroyPipeline(device,p,nullptr);for(auto p:transparency.billboards)if(p)vkDestroyPipeline(device,p,nullptr);if(transparency.billboard_pipeline_layout)vkDestroyPipelineLayout(device,transparency.billboard_pipeline_layout,nullptr);if(transparency.billboard_layout)vkDestroyDescriptorSetLayout(device,transparency.billboard_layout,nullptr);destroy_buffer(transparency.billboard_indices);for(uint32_t i=0;i<2;++i){destroy_buffer(transparency.billboard_vertices[i]);destroy_buffer(transparency.billboard_data[i]);destroy_buffer(transparency.billboard_projections[i]);}for(auto& p:transparency.glass)if(p.handle)vkDestroyPipeline(device,p.handle,nullptr);if(transparency.other_hdr_resolve)vkDestroyPipeline(device,transparency.other_hdr_resolve,nullptr);if(transparency.resolve)vkDestroyPipeline(device,transparency.resolve,nullptr);for(auto p:{transparency.pipeline_layout,transparency.resolve_pipeline_layout})if(p)vkDestroyPipelineLayout(device,p,nullptr);for(auto p:{transparency.layout,transparency.resolve_layout})if(p)vkDestroyDescriptorSetLayout(device,p,nullptr);for(auto* i:{&transparency.accum,&transparency.coverage,&transparency.csm})destroy_image(*i);for(uint32_t i=0;i<2;++i){destroy_buffer(transparency.objects[i]);destroy_buffer(transparency.materials[i]);destroy_buffer(transparency.instances[i]);}for(auto& b:transparency.shadow_constants)destroy_buffer(b);transparency.draws.clear();}
void render_glass_decal_layers(VkCommandBuffer cmd,WorldSlot& slot,const std::vector<uint32_t>& offsets,const std::vector<uint32_t>& instance_offsets,bool phase_new){
    bool any=false,new_glass=false;uint32_t old_passes=0;
    for(auto& b:decals.batches)if(b.role==8)any=true;
    for(auto& d:transparency.draws){uint32_t flags=d.packet.geometry.flags;new_glass|=(flags&2)==0;old_passes|=flags&48;}
    if(!any||(phase_new?!new_glass:!old_passes))return;
    const auto tests=VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT;
    auto copy_depth=[&](uint32_t layer){
        auto& image=transparency.glass_layers[layer];bool initialized=transparency.layers_initialized[layer];
        barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
        barrier(cmd,image.handle,initialized?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,initialized?VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT:VK_PIPELINE_STAGE_2_NONE,initialized?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
        VkImageCopy copy{};copy.srcSubresource=copy.dstSubresource={VK_IMAGE_ASPECT_DEPTH_BIT,0,0,1};copy.extent={extent.width,extent.height,1};
        vkCmdCopyImage(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&copy);
        barrier(cmd,world.gbuffer[3].handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        barrier(cmd,image.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        transparency.layers_initialized[layer]=true;
    };
    auto draw_depth=[&](uint32_t layer,uint32_t old_mask){
        bool newer=old_mask==0;auto& image=transparency.glass_layers[layer];
        barrier(cmd,image.handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,tests,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
        if(newer)barrier(cmd,decals.normals.handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT);
        VkRenderingAttachmentInfo normal{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};normal.imageView=decals.normals.view;normal.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;normal.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;normal.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
        VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};depth.imageView=image.view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;depth.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
        VkRenderingInfo r{VK_STRUCTURE_TYPE_RENDERING_INFO};r.renderArea={{0,0},extent};r.layerCount=1;r.colorAttachmentCount=newer?1:0;r.pColorAttachments=newer?&normal:nullptr;r.pDepthAttachment=&depth;
        vkCmdBeginRendering(cmd,&r);world_viewport(cmd,extent.width,extent.height);
        for(uint32_t i=0;i<transparency.draws.size();++i){
            auto& d=transparency.draws[i];auto& g=d.packet.geometry;
            if(newer?(g.flags&2)!=0:(g.flags&old_mask)==0)continue;
            // Both source depth paths always use clockwise back-face culling.
            auto& p=newer?transparency.glass_depth_culled[g.pipeline]:transparency.glass_depth_old[g.pipeline];
            if(!p.handle)throw std::runtime_error("glass decal layer pipeline unavailable");
            vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,p.handle);
            if(!bind_glass_owner(cmd,slot,2325+2*g.pipeline,g,offsets[i],uint32_t(world_align(96)*i),newer?(layer?transparency.glass_layers[0].view:world.gbuffer[3].view):VK_NULL_HANDLE)){
            auto set=world_set(slot,transparency.layout);world_write_buffer(set,0,slot.frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,1,slot.projections,64,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,2,transparency.objects[slot_index],g.object_bytes,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);world_write_buffer(set,3,transparency.materials[slot_index],96,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);
            if(newer){world_write_image(set,128,layer?transparency.glass_layers[0].view:world.gbuffer[3].view);world_write_image(set,257,{},transparency.point_sampler,true);}
            uint32_t dynamic[]{offsets[i],uint32_t(world_align(96)*i)};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,transparency.pipeline_layout,0,1,&set,2,dynamic);}
            auto& mesh=world.meshes.at(g.mesh);VkBuffer buffers[]{mesh.vertices.handle,transparency.instances[slot_index].handle};VkDeviceSize off[]{mesh.vertex_offset,instance_offsets[i]};vkCmdBindVertexBuffers(cmd,0,g.pipeline%5>=2?2:1,buffers,off);vkCmdBindIndexBuffer(cmd,mesh.indices.handle,mesh.index_offset,VK_INDEX_TYPE_UINT32);vkCmdDrawIndexed(cmd,mesh.index_count,g.instance_count,0,0,0);++transparency.stats.glass_layer_draws;
        }
        vkCmdEndRendering(cmd);
        barrier(cmd,image.handle,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,tests,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        if(newer)barrier(cmd,decals.normals.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    };
    auto draw_decals=[&](uint32_t layer,bool newer){
        auto& sampled=transparency.glass_layers[layer];auto& attachment=newer?sampled:world.gbuffer[3];
        barrier(cmd,attachment.handle,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,tests|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        VkRenderingAttachmentInfo colors[2]{};uint32_t n=0;
        for(auto* image:{&transparency.accum,&transparency.coverage}){
            barrier(cmd,image->handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
            colors[n].sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;colors[n].imageView=image->view;colors[n].imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;colors[n].loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;colors[n].storeOp=VK_ATTACHMENT_STORE_OP_STORE;++n;
        }
        VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};depth.imageView=attachment.view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;depth.storeOp=VK_ATTACHMENT_STORE_OP_NONE;
        VkRenderingInfo r{VK_STRUCTURE_TYPE_RENDERING_INFO};r.renderArea={{0,0},extent};r.layerCount=1;r.colorAttachmentCount=2;r.pColorAttachments=colors;r.pDepthAttachment=&depth;vkCmdBeginRendering(cmd,&r);
        render_decal_batches(cmd,slot,true,sampled.view,newer?VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);vkCmdEndRendering(cmd);
        barrier(cmd,attachment.handle,VK_IMAGE_LAYOUT_DEPTH_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,tests|VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    };
    // OLD distance passes retain one depth copy, and never replace normals.
    if(!phase_new&&old_passes){copy_depth(0);if(old_passes&16){draw_depth(0,4);draw_decals(0,false);}if(old_passes&32){draw_depth(0,8);draw_decals(0,false);}}
    // NEW geometry owns two independent opaque-depth copies and normal peels.
    if(phase_new&&new_glass)for(uint32_t layer=0;layer<2;++layer){copy_depth(layer);draw_depth(layer,0);draw_decals(layer,true);}
}
