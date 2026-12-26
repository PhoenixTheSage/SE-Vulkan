// Distant-sun depth map for ray tenants (Anomaly RayScene field 15): opaque casters a tenant's own ray scene does not
// hold. A map fills over several frames, a few casters each, so no frame pays for all of them. There are two images:
// managed code fills one while tenants sample the other by id, with the matrix published for the same frame.
// Casters are world draws with reserved bit 11 and use projection slot 76.
static constexpr uint32_t kFarSunView=11,kFarSunProjection=76;
struct FarSunState{Image images[2]{};bool initialized[2]{};uint32_t extent[2]{},next[2]{},resolution{},target{},piece{};bool configured{};float matrix[16]{};};
FarSunState far_sun;
// Piece 0 clears the target. A piece whose predecessor was lost with a refused frame clears it too: some distant shadows
// are then missing until the next map, and depth from another matrix never shows.
void set_far_sun(const float* matrix,uint32_t resolution,uint32_t target,uint32_t piece){
    if(recording||!matrix||target>1||resolution<256||resolution>8192)throw std::runtime_error("invalid far-sun view");
    for(uint32_t i=0;i<16;++i)if(!std::isfinite(matrix[i]))throw std::runtime_error("nonfinite far-sun matrix");
    std::memcpy(far_sun.matrix,matrix,64);far_sun.resolution=resolution;far_sun.target=target;far_sun.piece=piece;far_sun.configured=true;
}
void cleanup_far_sun(){for(auto& image:far_sun.images)if(image.handle)destroy_image(image);far_sun=FarSunState{};}
VkImageView far_sun_view(uint64_t index)const{return index<2&&far_sun.initialized[index]?far_sun.images[index].view:VK_NULL_HANDLE;}
void render_far_sun(VkCommandBuffer cmd,WorldSlot& slot){
    if(!far_sun.configured)return;
    far_sun.configured=false;frame_mark("far sun");
    const uint32_t back=far_sun.target;auto& image=far_sun.images[back];
    if(image.handle&&far_sun.extent[back]!=far_sun.resolution)retire_image(image);
    if(!image.handle){far_sun.extent[back]=far_sun.resolution;image=make_image(far_sun.resolution,far_sun.resolution,VK_FORMAT_D32_SFLOAT,VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT,VK_IMAGE_ASPECT_DEPTH_BIT);far_sun.initialized[back]=false;}
    const bool keep=far_sun.initialized[back];
    constexpr VkPipelineStageFlags2 readers=VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,tests=VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT;
    barrier(cmd,image.handle,keep?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
        readers,keep?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,tests,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
    VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};depth.imageView=image.view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;
    depth.loadOp=!keep||far_sun.piece==0||far_sun.piece!=far_sun.next[back]?VK_ATTACHMENT_LOAD_OP_CLEAR:VK_ATTACHMENT_LOAD_OP_LOAD;depth.storeOp=VK_ATTACHMENT_STORE_OP_STORE;depth.clearValue.depthStencil={1,0};
    VkRenderingInfo info{VK_STRUCTURE_TYPE_RENDERING_INFO};info.renderArea={{0,0},{far_sun.resolution,far_sun.resolution}};info.layerCount=1;info.pDepthAttachment=&depth;
    vkCmdBeginRendering(cmd,&info);world_viewport(cmd,far_sun.resolution,far_sun.resolution);
    std::vector<uint32_t> casters;
    for(uint32_t i:world.current().order){const auto& packet=world.current().draws[i].packet;if(!(packet.flags&512u)&&(packet.reserved&(1u<<kFarSunView)))casters.push_back(i);}
    if(!casters.empty())record_world_selection(cmd,slot,casters,int(kFarSunProjection-1));
    vkCmdEndRendering(cmd);record_count("far sun casters",double(casters.size()));
    barrier(cmd,image.handle,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
        tests,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,readers,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
    far_sun.initialized[back]=true;far_sun.next[back]=far_sun.piece+1;
}
