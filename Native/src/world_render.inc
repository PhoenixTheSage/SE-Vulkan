VkFormat other_hdr_format() const {return world.hdr_format==VK_FORMAT_B10G11R11_UFLOAT_PACK32?VK_FORMAT_R16G16B16A16_SFLOAT:VK_FORMAT_B10G11R11_UFLOAT_PACK32;}
template<class Build> void hdr_pipeline_pair(VkPipeline& current,VkPipeline& other,Build build){
    require_probe_format();VkPipeline a{},b{};
    try{a=build(world.hdr_format);b=build(other_hdr_format());}catch(...){if(a)vkDestroyPipeline(device,a,nullptr);if(b)vkDestroyPipeline(device,b,nullptr);throw;}
    if(current)vkDestroyPipeline(device,current,nullptr);if(other)vkDestroyPipeline(device,other,nullptr);current=a;other=b;
}
void set_hdr_quality(uint32_t high){
    if(high>1)throw std::runtime_error("invalid HDR quality change/state");
    VkFormat format=high?VK_FORMAT_R16G16B16A16_SFLOAT:VK_FORMAT_B10G11R11_UFLOAT_PACK32;
    // Unchanged (nearly every frame): nothing to do, even while another build stage's upload batch is open.
    if(format==world.hdr_format)return;
    if(recording || batching_uploads)throw std::runtime_error("invalid HDR quality change/state");require_probe_format();wait(next_completion);
    for(uint32_t i=0;i<4;++i)std::swap(world.lights[i],world.other_hdr_lights[i]);
    for(uint32_t i=1;i<3;++i)std::swap(environment.pipelines[i],environment.other_hdr[i]);
    std::swap(transparency.resolve,transparency.other_hdr_resolve);
    for(uint32_t i=0;i<32;++i)if(i&8){std::swap(transparency.billboards[i],transparency.other_hdr_billboards[i]);std::swap(transparency.top_billboards[i],transparency.other_hdr_top_billboards[i]);}
    for(uint32_t i:{1u,5u,6u,7u,8u})std::swap(post.stages[i].pipeline,post.stages[i].other_hdr);
    world.hdr_format=format;world.width=world.height=0;
}
VkShaderModule world_file_shader(const char* name,VkShaderStageFlagBits stage=VK_SHADER_STAGE_FRAGMENT_BIT){
    auto path=std::filesystem::path(shader_directory)/(std::string(name)+".spv");std::ifstream f(path,std::ios::binary|std::ios::ate);
    if(!f || f.tellg()<20 || f.tellg()>16*1024*1024 || f.tellg()%4)throw std::runtime_error("world glue shader missing: "+path.string());
    std::vector<uint32_t> words(static_cast<size_t>(f.tellg())/4);f.seekg(0);f.read(reinterpret_cast<char*>(words.data()),words.size()*4);
    SpvReflectShaderModule reflection{};auto result=world_shader(words.data(),words.size()*4,stage,reflection);spvReflectDestroyShaderModule(&reflection);return result;
}
void init_world_lighting(uint32_t kind,const void* data,uint64_t bytes){
    if(recording || kind>5)throw std::runtime_error("invalid stock lighting kind");wait(next_completion);init_world_layouts();
    SpvReflectShaderModule r{};VkShaderModule module{};
    try{module=world_shader(data,bytes,kind==0?VK_SHADER_STAGE_VERTEX_BIT:VK_SHADER_STAGE_FRAGMENT_BIT,r);
        const std::vector<VkVertexInputBindingDescription> bindings{{0,24,VK_VERTEX_INPUT_RATE_VERTEX}};
        if(kind==0)for(uint32_t i=0;i<r.input_variable_count;++i){const auto& v=*r.input_variables[i];if(v.decoration_flags&SPV_REFLECT_DECORATION_BUILT_IN)continue;
            if(v.location>1)throw std::runtime_error("unsupported stock fullscreen vertex layout");world.fullscreen_attributes.push_back({v.location,0,static_cast<VkFormat>(v.format),v.location==0?0u:16u});}
        const auto& attributes=world.fullscreen_attributes;
        if(kind==0){if(world.fullscreen)throw std::runtime_error("fullscreen stock shader already initialized");world.fullscreen=module;module={};fullscreen_outputs=stage_outputs(r,"stock fullscreen");
            auto compose=world_file_shader("world_compose_ps"),resolve=VkShaderModule{};
            try{resolve=world_file_shader("world_shadow_ps");VkFormat format=VK_FORMAT_R8_UNORM;
                world.compose=world_graphics(world.fullscreen,"__vertex_shader",compose,"main",world.light_pipeline_layout,bindings,attributes,&color_format,1,true,false,false,true);
                world.compose_format=color_format;
                world.resolve=world_graphics(world.fullscreen,"__vertex_shader",resolve,"main",world.light_pipeline_layout,bindings,attributes,&format,1,false);
                vkDestroyShaderModule(device,compose,nullptr);vkDestroyShaderModule(device,resolve,nullptr);
            }catch(...){if(compose)vkDestroyShaderModule(device,compose,nullptr);if(resolve)vkDestroyShaderModule(device,resolve,nullptr);throw;}}
        else {if(!world.fullscreen)throw std::runtime_error("initialize stock fullscreen shader first");
            for(uint32_t i=0;i<r.descriptor_binding_count;++i){auto& b=r.descriptor_bindings[i];bool ok=b.set==0 && b.count==1 && ((b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_UNIFORM_BUFFER && ((b.binding==0 && b.block.size==1280)||(kind>=3 && b.binding==1 && b.block.size==208))) ||
                (b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLED_IMAGE && (b.binding==128||b.binding==129||b.binding==130||b.binding==131||b.binding==138||b.binding==139||b.binding==140||b.binding==143||b.binding==145||b.binding==147||(kind>=3 && (b.binding==141 || (kind==4 && b.binding==142))))) ||
                (kind==2 && b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_STORAGE_BUFFER && (b.binding==141||b.binding==142)) || (b.descriptor_type==SPV_REFLECT_DESCRIPTOR_TYPE_SAMPLER && (b.binding==256||b.binding==258||b.binding==259||(kind==4 && b.binding==271))));
                if(!ok)throw std::runtime_error("stock lighting reflection exceeds supported resource contract");}
            if(kind==5){
                VkPhysicalDeviceProperties props{};vkGetPhysicalDeviceProperties(physical,&props);if(props.limits.maxColorAttachments<7)throw std::runtime_error("lighting terms require seven diagnostic color attachments");
                std::array<VkFormat,7> formats;formats.fill(VK_FORMAT_R32G32B32A32_SFLOAT);
                auto pipeline=world_graphics(world.fullscreen,"__vertex_shader",module,"__pixel_shader",world.light_pipeline_layout,bindings,attributes,formats.data(),uint32_t(formats.size()),false);
                if(world.lighting_terms_pipeline)vkDestroyPipeline(device,world.lighting_terms_pipeline,nullptr);world.lighting_terms_pipeline=pipeline;
            }else{auto layout=kind>=3?world.spot_pipeline_layout:world.light_pipeline_layout;
            hdr_pipeline_pair(world.lights[kind-1],world.other_hdr_lights[kind-1],[&](VkFormat format){return world_graphics(world.fullscreen,"__vertex_shader",module,"__pixel_shader",layout,bindings,attributes,&format,1,false,false,true);});if(post.lighting[kind-1].generation){post_destroy_stage(post.lighting[kind-1]);++post.revision;}}}
        spvReflectDestroyShaderModule(&r);if(module)vkDestroyShaderModule(device,module,nullptr);
    }catch(...){if(r._internal)spvReflectDestroyShaderModule(&r);if(module)vkDestroyShaderModule(device,module,nullptr);throw;}
}
void validate_world_packet(const SevkWorldDraw& d,SevkQueueValidationStats& stats,WorldTextureValidationCache<>& validated){
const auto& pipelines=world.pipelines;const auto& meshes=world.meshes;const auto& voxels=world.voxel_materials;const auto& material_textures=textures;
++stats.draws;++stats.mesh_checks;if(d.size!=sizeof(d)||!world_surface(d.pipeline)||!pipelines[d.pipeline].handle||!pipelines[world_base_pipeline(d.pipeline)+32].handle||!meshes.count(d.mesh)||!d.object_constants||d.object_bytes!=pipelines[d.pipeline].object_bytes||!d.instance_count||d.instance_count>1000000)throw std::runtime_error("invalid world draw/pipeline/geometry/constants");
        if((d.flags&0x18000000u)==0x18000000u)throw std::runtime_error("conflicting model raster flags");
        if(world_blended_decal(d.pipeline) && (d.flags&(512u|16384u))!=(512u|16384u))throw std::runtime_error("mesh decal must exclude depth and forward passes");
        bool instanced=pipelines[d.pipeline].type>=2;if(instanced && !d.instances)throw std::runtime_error("missing instance stream");if(!instanced && d.instance_count!=1)throw std::runtime_error("rigid/skinned draw cannot consume an instance stream");
        if(world_voxel(d.pipeline)){++stats.voxel_checks;if(!voxels.count(d.color))throw std::runtime_error("missing voxel material group");}
        else {
            auto validate=[&](uint64_t id){++stats.texture_checks;if(!material_textures.count(id))throw std::runtime_error("world draw references missing material texture");};
            if(world.texture_validation_cache){if(validated.validate({d.color,d.normal,d.extensions,d.alpha},validate))++stats.hits;}
            else for(uint64_t id:{d.color,d.normal,d.extensions,d.alpha})validate(id);
        }

}
void begin_next_submission(){
    // During overlap recording holds one submission: every queue (the empty clear and QueueWorld can both run
    // in one frame) takes the other one and resets it, instead of toggling onto the one being recorded.
    if(overlap_from_caller())world.active_submission=uint32_t(world.recording_submission)^1u;
    else{world.current().queued=false;world.active_submission^=1u;}
    world.current().main_owner_orders.clear();
}
bool world_new_main_ordered()const{return !world.current().main_owner_orders.empty()||!world.resident_main_owners.empty();}
// Replaces only the owner map, so it does not settle a deferred world intake.
void set_world_main_owners(const SevkMainOwnerOrder* owners,uint32_t count){
    if(frame_open()||!world.current().queued||(!owners&&count)||count>1000000)throw std::runtime_error("main owner orders must precede frame recording");
    std::unordered_map<uint32_t,uint32_t> next;next.reserve(count);for(uint32_t i=0;i<count;++i)if(!owners[i].group||!next.emplace(owners[i].owner,owners[i].group).second)throw std::runtime_error("invalid or duplicate main owner order");world.current().main_owner_orders=std::move(next);
}
void set_world_main_order(const SevkMainDrawOrder* orders,uint32_t count){
    if(pending_world.active){if(frame_open()||count!=pending_world.draws.size()||(!orders&&count))throw std::runtime_error("main group metadata must match the queued legacy draws");
        for(uint32_t i=0;i<count;++i)if(!orders[i].group)throw std::runtime_error("main group order must be nonzero");
        pending_world.main_order.assign(orders,orders+count);pending_world.has_main=true;return;}
    if(frame_open())throw std::runtime_error("main group metadata must match the queued legacy draws");
    settle_cells();apply_world_main_order(orders,count);
}
// The frame_open() guard is the setter's: end_frame settles a deferred intake while frame_open().
void apply_world_main_order(const SevkMainDrawOrder* orders,uint32_t count){
    if(!world.current().queued||count!=world.current().draws.size()||(!orders&&count))throw std::runtime_error("main group metadata must match the queued legacy draws");
    for(uint32_t i=0;i<count;++i)if(!orders[i].group)throw std::runtime_error("main group order must be nonzero");
    for(uint32_t i=0;i<count;++i){world.current().draws[i].main_order=orders[i].group;world.current().draws[i].main_part=orders[i].part;}
}
// Optional logical owners of the queued draws; they break equal stock OLD keys.
void set_world_draw_owners(const uint32_t* owners,uint32_t count){
    if(pending_world.active){if(frame_open()||count!=pending_world.draws.size()||(count&&!owners))throw std::runtime_error("draw owners must match queued draws");pending_world.owners.assign(owners,owners+count);pending_world.has_owners=true;return;}
    if(frame_open())throw std::runtime_error("draw owners must match queued draws");
    apply_world_draw_owners(owners,count);
}
void apply_world_draw_owners(const uint32_t* owners,uint32_t count){
    if(!world.current().queued||count!=world.current().draws.size()||(count&&!owners))throw std::runtime_error("draw owners must match queued draws");
    for(uint32_t i=0;i<count;i++)world.current().draws[i].owner=owners[i];
}
void set_world_old_order(const SevkOldPartOrder* orders,uint32_t count){
    if(pending_world.active){if(frame_open()||count!=pending_world.draws.size()||(count&&!orders))throw std::runtime_error("OLD metadata must match queued draws");for(uint32_t i=0;i<count;i++)validate_old_order(orders[i]);pending_world.old_order.assign(orders,orders+count);pending_world.has_old=true;return;}
    if(frame_open())throw std::runtime_error("OLD metadata must match queued draws");
    apply_world_old_order(orders,count);
}
void apply_world_old_order(const SevkOldPartOrder* orders,uint32_t count){
    if(count!=world.current().draws.size()||(count&&!orders))throw std::runtime_error("OLD metadata must match queued draws");
    for(uint32_t i=0;i<count;i++){validate_old_order(orders[i]);if(orders[i].valid&&!(world.current().draws[i].packet.flags&0x04000000u))throw std::runtime_error("OLD metadata requires source OLD provenance");}
    for(uint32_t i=0;i<count;i++)world.current().draws[i].old_order=orders[i];
}
void queue_world(const void* frame,uint32_t frame_bytes,const float* projection,const float* inverse,const SevkWorldDraw* draws,uint32_t count,const uint64_t* object_ids=nullptr,const uint8_t* objects=nullptr,uint32_t object_bytes=0,const uint8_t* instances=nullptr,uint32_t instance_bytes=0){settle_cells();
    critical_profile::Scope critical_queue(critical_profile::QueueOwner,true);
    auto queued_at=std::chrono::steady_clock::now();
    if(frame_open())throw std::runtime_error("world packets must precede begin_frame");
    begin_next_submission();
    world.current().queue_us=0;world.current().queue_work=SevkQueueWorkStats{sizeof(SevkQueueWorkStats),SEVK_ABI_VERSION};
    world.current().recipe_stats=SevkRecipeStats{sizeof(SevkRecipeStats),SEVK_ABI_VERSION};
    world.current().validation_stats=SevkQueueValidationStats{sizeof(SevkQueueValidationStats),SEVK_ABI_VERSION,world.texture_validation_cache?1u:0u};
    WorldTextureValidationCache<> validated_textures;
    world.current().queued=false;world.current().draws.clear();world.current().voxel_commands.clear();world.current().voxel_run_end.clear();world.current().voxel_resident_commands.clear();world.current().voxel_resident_draws.clear();world.current().voxel_resident_buckets.clear();world.current().voxel_shadow_commands.clear();world.current().voxel_shadow_draws.clear();world.current().voxel_shadow_buckets.clear();if(!frame && !count)return;
    if(!frame || frame_bytes!=1280 || !projection || !inverse || (!draws && count) || !world.lights[0] || !world.lights[1] || !world.lights[2])throw std::runtime_error("world packet/assets contract mismatch");
    uint32_t point_capacity;std::memcpy(&point_capacity,static_cast<const uint8_t*>(frame)+784,4);
    uint32_t point_count=0;for(uint32_t i=0;i<light_count;++i)if(!(lights[i].flags&1))++point_count;
    // maxTileLights is the per-tile list length (at most render_limits::tile_point_lights); the total is the user limit.
    if(point_capacity>render_limits::tile_point_lights||point_count>point_light_limit)throw std::runtime_error("point-light list exceeds the point-light limit");
    world.current().draws.reserve(count);world.current().instances.clear();
    bool retained=object_ids!=nullptr;if(retained!=world.retained_objects){for(auto& slot:world.slots)slot.object_versions.clear();}
    world.retained_objects=retained;
    if(retained){world.object_records.alignment=uint32_t(world.alignment);world.object_records.begin();}
    uint64_t object_total=0;for(uint32_t i=0;i<count;++i){const auto& d=draws[i];if(!world_surface(d.pipeline) || d.object_bytes!=world.pipelines[d.pipeline].object_bytes)throw std::runtime_error("invalid world object layout");object_total+=world_align(d.object_bytes);}
    // Packet count and object/instance bytes grow with the scene; the bound is the device's (world_arena_limit).
    world_capacity::require(object_total,world_arena_limit,"world object batch");
    auto copy_at=std::chrono::steady_clock::now();bool blob=objects!=nullptr;
    if(blob){
        if(retained || object_bytes!=object_total || (instance_bytes && !instances))throw std::runtime_error("world blob contract mismatch");
        world_capacity::require(instance_bytes,world_arena_limit,"world instance blob");
        world.current().draw_objects.assign(objects,objects+object_bytes);
        if(instance_bytes)world.current().instances.data.assign(instances,instances+instance_bytes);
    }else if(!retained)world.current().draw_objects.resize(size_t(object_total));uint32_t object_cursor=0;
    world.current().queue_work.copy_us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-copy_at).count());
    auto validate_at=std::chrono::steady_clock::now();
    if(blob && world.parallel_queue && count>=2048){
        uint32_t workers=std::min(4u,sevk_jobs::shared().worker_count()+1);
        world.current().queue_work.enabled=1;world.current().queue_work.workers=workers;world.current().draws.resize(count);
        // Validate canonical object slice order before sharing disjoint ranges.
        for(uint32_t i=0;i<count;i++){const auto& d=draws[i];uint64_t at=reinterpret_cast<uintptr_t>(d.object_constants)-1;
            if(!d.object_constants || at%world.alignment || at!=object_cursor || at+d.object_bytes>object_bytes)throw std::runtime_error("invalid world object blob offset");object_cursor+=uint32_t(world_align(d.object_bytes));}
        auto* critical_frame=critical.input_frame();
        auto range=[&](uint32_t begin,uint32_t end){critical_profile::Bind bind(critical_frame?&critical_frame->workers[8+uint64_t(begin)*workers/count]:nullptr);critical_profile::Scope task(critical_profile::QueueWorker,true);SevkQueueValidationStats stats{sizeof(SevkQueueValidationStats),SEVK_ABI_VERSION,world.texture_validation_cache?1u:0u};WorldTextureValidationCache<> cache;
            for(uint32_t i=begin;i<end;i++){const auto& d=draws[i];validate_world_packet(d,stats,cache);WorldDraw own{};own.packet=d;own.object_n=d.object_bytes;own.object_at=uint32_t(reinterpret_cast<uintptr_t>(d.object_constants)-1);
                if(world.pipelines[d.pipeline].type>=2){own.instance_n=d.instance_count*64;uint64_t at=reinterpret_cast<uintptr_t>(d.instances)-1;if(at%64 || at+own.instance_n>instance_bytes)throw std::runtime_error("invalid world instance blob offset");own.instance_at=uint32_t(at);}
                own.packet.object_constants=nullptr;own.packet.instances=nullptr;world.current().draws[i]=own;}
            return stats;};
        std::array<SevkQueueValidationStats,4> lanes{};
        sevk_jobs::parallel_for(sevk_jobs::QueueValidate,sevk_jobs::Priority::High,workers,workers,[&](uint32_t worker){lanes[worker]=range(count*worker/workers,count*(worker+1)/workers);});
        auto merge=[&](const SevkQueueValidationStats& stats){world.current().validation_stats.draws+=stats.draws;world.current().validation_stats.mesh_checks+=stats.mesh_checks;world.current().validation_stats.texture_checks+=stats.texture_checks;world.current().validation_stats.voxel_checks+=stats.voxel_checks;world.current().validation_stats.hits+=stats.hits;};
        for(uint32_t worker=0;worker<workers;worker++)merge(lanes[worker]);
    }else{
        world.current().queue_work.workers=1;
    for(uint32_t i=0;i<count;++i){const auto& d=draws[i];validate_world_packet(d,world.current().validation_stats,validated_textures);bool instanced=world.pipelines[d.pipeline].type>=2;
        WorldDraw own{};own.packet=d;own.object_n=d.object_bytes;
        if(retained)own.object_at=world.object_records.select(object_ids[i],d.object_constants,d.object_bytes);
        else if(blob){uint64_t offset=reinterpret_cast<uintptr_t>(d.object_constants)-1;if(offset%world.alignment || offset!=object_cursor || offset+d.object_bytes>object_bytes)throw std::runtime_error("invalid world object blob offset");own.object_at=uint32_t(offset);object_cursor+=uint32_t(world_align(d.object_bytes));}
        else{own.object_at=object_cursor;std::memcpy(world.current().draw_objects.data()+object_cursor,d.object_constants,d.object_bytes);object_cursor+=uint32_t(world_align(d.object_bytes));}
        if(instanced){own.instance_n=d.instance_count*64;if(blob){uint64_t offset=reinterpret_cast<uintptr_t>(d.instances)-1;if(offset%64 || offset+own.instance_n>instance_bytes)throw std::runtime_error("invalid world instance blob offset");own.instance_at=uint32_t(offset);}else own.instance_at=world.current().instances.append(d.instances,own.instance_n);}
        own.packet.object_constants=nullptr;own.packet.instances=nullptr;world.current().draws.push_back(own);}
    }
    world.current().queue_work.draws=count;world.current().queue_work.validation_us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-validate_at).count());
    std::memcpy(world.current().frame.data(),frame,1280);std::memcpy(world.current().projection.data(),projection,64);std::memcpy(world.current().inverse.data(),inverse,64);world.current().queued=true;capture_queued_view();world.current().queue_us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-queued_at).count());
}
VkDescriptorSet world_set(WorldSlot& s,VkDescriptorSetLayout layout,VkDescriptorPool private_pool=nullptr){std::unique_lock<std::mutex> owner(world_descriptor_mutex,std::defer_lock);if(!private_pool)owner.lock();VkDescriptorSetAllocateInfo a{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};a.descriptorPool=private_pool?private_pool:s.pool;a.descriptorSetCount=1;a.pSetLayouts=&layout;VkDescriptorSet result{};check(vkAllocateDescriptorSets(device,&a,&result),"allocate world frame descriptors");return result;}
VkDescriptorSet world_cached_set(WorldSlot& s,VkDescriptorSetLayout layout,bool& keep){VkDescriptorSetAllocateInfo a{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};a.descriptorPool=s.material_pool;a.descriptorSetCount=1;a.pSetLayouts=&layout;VkDescriptorSet result{};if(vkAllocateDescriptorSets(device,&a,&result)==VK_SUCCESS){keep=true;return result;}keep=false;a.descriptorPool=s.pool;check(vkAllocateDescriptorSets(device,&a,&result),"allocate world material descriptors");return result;}
void release_cached_materials(WorldSlot& s){++s.material_epoch;++s.material_revision;if(s.material_pool)check(vkResetDescriptorPool(device,s.material_pool,0),"recycle cached world descriptors");s.material_cache.clear();s.material_stale=false;s.dirty_textures.clear();s.dirty_arrays.clear();s.dirty_voxels.clear();++performance.material_resets;}
void recycle_cached_materials(){for(auto& s:world.slots)s.material_stale=true;}
void recycle_cached_texture(uint64_t id){invalidate_world_recipes(0,id);for(auto& s:world.slots)s.dirty_textures.insert(id);if(world.shadow_alpha_textures.count(id))saved_shadows=false;}
void recycle_cached_array(uint64_t id){invalidate_world_recipes(5,id);++world.voxel_bindless_version;for(auto& s:world.slots)s.dirty_arrays.insert(id);}
void recycle_cached_voxel(uint64_t id){invalidate_world_recipes(6,id);for(auto& s:world.slots)s.dirty_voxels.insert(id);}
// Called only after this descriptor slot's GPU completion. Other slots retain
// their sets and dirty identities until their own completion is known.
void release_dirty_materials(WorldSlot& s){
    if(s.dirty_textures.empty() && s.dirty_arrays.empty() && s.dirty_voxels.empty())return;
    std::vector<VkDescriptorSet> retired_sets;
    for(auto it=s.material_cache.begin();it!=s.material_cache.end();){const auto& k=it->first;
        bool dirty=k.kind&1? s.dirty_voxels.count(k.a)||s.dirty_arrays.count(k.b)||s.dirty_arrays.count(k.c)||s.dirty_arrays.count(k.d)||s.dirty_textures.count(k.e)||s.dirty_textures.count(k.f)||s.dirty_textures.count(0)
                            :s.dirty_textures.count(k.a)||s.dirty_textures.count(k.b)||s.dirty_textures.count(k.c)||s.dirty_textures.count(k.d);
        if(dirty){retired_sets.push_back(it->second);it=s.material_cache.erase(it);}else ++it;
    }
    if(!retired_sets.empty()){++s.material_revision;check(vkFreeDescriptorSets(device,s.material_pool,uint32_t(retired_sets.size()),retired_sets.data()),"free replaced material descriptors");}
    s.dirty_textures.clear();s.dirty_arrays.clear();s.dirty_voxels.clear();
}
void world_write_buffer(VkDescriptorSet set,uint32_t binding,Buffer& buffer,uint64_t bytes,VkDescriptorType type){VkDescriptorBufferInfo b{buffer.handle,0,bytes};VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=binding;w.descriptorCount=1;w.descriptorType=type;w.pBufferInfo=&b;vkUpdateDescriptorSets(device,1,&w,0,nullptr);}
void world_write_image(VkDescriptorSet set,uint32_t binding,VkImageView view,VkSampler sample={},bool sampler_only=false){VkDescriptorImageInfo i{sample,view,sampler_only?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=binding;w.descriptorCount=1;w.descriptorType=sampler_only?VK_DESCRIPTOR_TYPE_SAMPLER:VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;w.pImageInfo=&i;vkUpdateDescriptorSets(device,1,&w,0,nullptr);}
WorldSetKey world_set_key(const WorldDraw& draw,uint32_t kind){
    WorldSetKey key{};key.bytes=draw.packet.object_bytes;key.kind=kind|(world_voxel(draw.packet.pipeline)?1u:0u);
    if(world_voxel(draw.packet.pipeline)){const auto& m=world.voxel_materials.at(draw.packet.color);key.a=draw.packet.color;key.b=m.arrays[0];key.c=m.arrays[1];key.d=m.arrays[2];key.e=m.random;key.f=draw.packet.alpha;}
    else {key.a=draw.packet.color;key.b=draw.packet.normal;key.c=draw.packet.extensions;key.d=draw.packet.alpha;}
    return key;
}
VkDescriptorSet world_material(WorldSlot& slot,const WorldDraw& draw,VkDescriptorSetLayout layout={},bool* persistent=nullptr){
    WorldSetKey key=world_set_key(draw,layout?2u:0u);if(!layout){auto cached=slot.material_cache.find(key);if(cached!=slot.material_cache.end()){++performance.material_hits;if(persistent)*persistent=true;return cached->second;}++performance.material_misses;}
    bool keep=false;auto set=layout?world_set(slot,layout):world_cached_set(slot,world.material_layout,keep);
    std::array<VkWriteDescriptorSet,24> writes{};std::array<VkDescriptorBufferInfo,8> buffers{};std::array<VkDescriptorImageInfo,16> images{};uint32_t nw=0,nb=0,ni=0;
    auto buffer=[&](uint32_t binding,Buffer& source,uint64_t bytes,VkDescriptorType type){buffers[nb]={source.handle,0,bytes};writes[nw]=VkWriteDescriptorSet{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[nw].dstSet=set;writes[nw].dstBinding=binding;writes[nw].descriptorCount=1;writes[nw].descriptorType=type;writes[nw].pBufferInfo=&buffers[nb];++nw;++nb;};
    auto image=[&](uint32_t binding,VkImageView view,VkSampler sample={},bool sampler_only=false){images[ni]={sample,view,sampler_only?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};writes[nw]=VkWriteDescriptorSet{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[nw].dstSet=set;writes[nw].dstBinding=binding;writes[nw].descriptorCount=1;writes[nw].descriptorType=sampler_only?VK_DESCRIPTOR_TYPE_SAMPLER:VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;writes[nw].pImageInfo=&images[ni];++nw;++ni;};
    buffer(0,slot.frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);buffer(1,slot.projections,64,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);buffer(2,slot.objects,draw.packet.object_bytes,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);
    if(world_voxel(draw.packet.pipeline)){const auto& m=world.voxel_materials.at(draw.packet.color);buffer(6,const_cast<Buffer&>(m.constants),30720,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);for(uint32_t i=0;i<6;++i)image(138+i,world.arrays.at(m.arrays[i%3]).view);image(157,m.random?textures.at(m.random).image.view:stock.dither.view);}
    const uint64_t ids[]{world_voxel(draw.packet.pipeline)?0:draw.packet.color,world_voxel(draw.packet.pipeline)?0:draw.packet.normal,world_voxel(draw.packet.pipeline)?0:draw.packet.extensions,draw.packet.alpha};for(uint32_t i=0;i<4;++i)image(128+i,world_voxel(draw.packet.pipeline)?textures.at(ids[i]).image.view:model_texture_view(ids[i]));
    image(156,stock.dither.view);for(uint32_t i:{258u,259u})image(i,{},standard_sampler(i),true);vkUpdateDescriptorSets(device,nw,writes.data(),0,nullptr);if(keep)slot.material_cache.emplace(key,set);if(persistent)*persistent=keep;return set;
}
VkDescriptorSet probe_geometry_set(WorldSlot& slot,const WorldDraw& draw,Buffer& frame,Buffer& projection){
    // Probe sets name this slot's probe uniforms and the CSM view. Those are not
    // part of the material key, so the set lives only in the frame pool.
    auto key=world_set_key(draw,2u);auto cached=slot.probe_materials.find(key);if(cached!=slot.probe_materials.end())return cached->second;
    auto set=world_set(slot,probes.material_layout);
    std::array<VkWriteDescriptorSet,24> writes{};std::array<VkDescriptorBufferInfo,8> buffers{};std::array<VkDescriptorImageInfo,16> images{};uint32_t nw=0,nb=0,ni=0;
    auto buffer=[&](uint32_t binding,Buffer& source,uint64_t bytes,VkDescriptorType type){buffers[nb]={source.handle,0,bytes};writes[nw]=VkWriteDescriptorSet{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[nw].dstSet=set;writes[nw].dstBinding=binding;writes[nw].descriptorCount=1;writes[nw].descriptorType=type;writes[nw].pBufferInfo=&buffers[nb];++nw;++nb;};
    auto image=[&](uint32_t binding,VkImageView view,VkSampler sample={},bool sampler_only=false){images[ni]={sample,view,sampler_only?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};writes[nw]=VkWriteDescriptorSet{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};writes[nw].dstSet=set;writes[nw].dstBinding=binding;writes[nw].descriptorCount=1;writes[nw].descriptorType=sampler_only?VK_DESCRIPTOR_TYPE_SAMPLER:VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;writes[nw].pImageInfo=&images[ni];++nw;++ni;};
    buffer(0,frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);buffer(1,projection,64,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);buffer(2,slot.objects,draw.packet.object_bytes,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);buffer(4,transparency.shadow_constants[slot_index],1200,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);buffer(7,probes.forward_projection[slot_index][probes.work_face],64,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);
    if(world_voxel(draw.packet.pipeline)){const auto& material=world.voxel_materials.at(draw.packet.color);buffer(6,const_cast<Buffer&>(material.constants),30720,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);for(uint32_t j=0;j<6;++j)image(138+j,world.arrays.at(material.arrays[j%3]).view);image(157,material.random?textures.at(material.random).image.view:stock.dither.view);}
    uint64_t ids[]{world_voxel(draw.packet.pipeline)?0:draw.packet.color,world_voxel(draw.packet.pipeline)?0:draw.packet.normal,world_voxel(draw.packet.pipeline)?0:draw.packet.extensions,draw.packet.alpha};for(uint32_t j=0;j<4;++j)image(128+j,world_voxel(draw.packet.pipeline)?textures.at(ids[j]).image.view:model_texture_view(ids[j]));image(144,transparency.csm.view);image(156,stock.dither.view);for(uint32_t j:{258u,259u})image(j,{},standard_sampler(j),true);image(271,{},shadow_sampler,true);
    vkUpdateDescriptorSets(device,nw,writes.data(),0,nullptr);slot.probe_materials.emplace(key,set);return set;
}
void world_viewport(VkCommandBuffer cmd,uint32_t width,uint32_t height){VkViewport v{0,float(height),float(width),-float(height),0,1};VkRect2D s{{0,0},{width,height}};vkCmdSetViewport(cmd,0,1,&v);vkCmdSetScissor(cmd,0,1,&s);}
void world_targets(){
    if(world.width==extent.width && world.height==extent.height)return;for(auto& i:world.gbuffer)retire_image(i);retire_image(world.hdr);retire_image(world.shadows);world.initialized=false;
    for(uint32_t i=0;i<3;++i)world.gbuffer[i]=make_image(extent.width,extent.height,stock_formats[i],VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
    world.gbuffer[3]=make_image(extent.width,extent.height,VK_FORMAT_D32_SFLOAT,VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_DEPTH_STENCIL_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_DEPTH_BIT);
    VkFormatProperties hdr_properties{};vkGetPhysicalDeviceFormatProperties(physical,world.hdr_format,&hdr_properties);
    world.hdr=make_image(extent.width,extent.height,world.hdr_format,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT|(ray.supported&&(hdr_properties.optimalTilingFeatures&VK_FORMAT_FEATURE_STORAGE_IMAGE_BIT)?VK_IMAGE_USAGE_STORAGE_BIT:0),VK_IMAGE_ASPECT_COLOR_BIT);
    world.shadows=make_image(extent.width,extent.height,VK_FORMAT_R8_UNORM,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_SAMPLED_BIT|VK_IMAGE_USAGE_STORAGE_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT,VK_IMAGE_ASPECT_COLOR_BIT);world.width=extent.width;world.height=extent.height;
}
// Authenticated 1280-byte stock Frame: Screen.resolution (568), Light.tiles_num (764), Light.tiles_x (780).
// Stage A resolves the world size once and builds these constants, AO/postprocess and guest state for it. An
// upscaler mode change that lands between stage A and recording (ngx/fsr_apply_scale read the live request)
// must not move the world to a size the queued constants do not describe: the stock tile pass would index the
// tile buffer with the old grid and leave count words unwritten ("GPU tile list exceeds point budget").
bool queued_world_extent(VkExtent2D& out)const{
    const auto& frame=world.current().frame;float w,h;uint32_t tiles_x,tiles_num;
    std::memcpy(&w,frame.data()+568,4);std::memcpy(&h,frame.data()+572,4);std::memcpy(&tiles_num,frame.data()+764,4);std::memcpy(&tiles_x,frame.data()+780,4);
    if(!(w>=1&&h>=1&&w<=16384&&h<=16384))return false;
    uint32_t width=uint32_t(w),height=uint32_t(h);if(float(width)!=w||float(height)!=h)return false;
    if(tiles_x!=(width+15)/16||tiles_num!=tiles_x*((height+15)/16))return false;
    out={width,height};return true;
}
// The world render size for a queued frame: the size its Frame was built for, else the logical output at render_fraction.
// EndFrame's world extent and the guest frame (Anomaly, DLSS/FSR producers) both read this, so they cannot disagree.
VkExtent2D world_render_extent(VkExtent2D output)const{
    if(VkExtent2D queued{};queued_world_extent(queued))return queued;
    uint32_t logical_w=sprite_w?sprite_w:output.width,logical_h=sprite_h?sprite_h:output.height;
    return {std::max(1u,uint32_t(std::lround(logical_w*render_fraction))),std::max(1u,uint32_t(std::lround(logical_h*render_fraction)))};
}
uint32_t point_tile_capacity(){
    // Authenticated 1280-byte stock Frame: EnvironmentLight.MaxTileLigths.
    uint32_t capacity;std::memcpy(&capacity,world.current().frame.data()+784,4);
    if(capacity>render_limits::tile_point_lights)throw std::runtime_error("invalid stock point-light tile capacity");return capacity;
}
void world_light_data(WorldSlot& s){
    uint32_t total_points=0;for(uint32_t i=0;i<light_count;++i)if(!(lights[i].flags&1))++total_points;
    record_count("point lights",double(total_points));if(light_tiles.stats.have_result&&light_tiles.stats.tiles)record_count("point tile lights",double(light_tiles.stats.assignments)/light_tiles.stats.tiles);
    uint32_t capacity=point_tile_capacity();if(total_points>point_light_limit)throw std::runtime_error("point-light list exceeds the point-light limit");
    world_buffer(s.point_lights,std::max(1u,total_points)*48,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);
    auto* data=static_cast<float*>(s.point_lights.mapped);std::memset(data,0,std::max(1u,total_points)*48);
    uint32_t points=0,spots=0;const float* view=reinterpret_cast<const float*>(world.current().frame.data());
    auto transform=[&](const float* p,float* o){for(uint32_t c=0;c<3;++c)o[c]=p[0]*view[c]+p[1]*view[4+c]+p[2]*view[8+c]+view[12+c];};
    for(uint32_t i=0;i<light_count;++i){const auto& l=lights[i];if(l.flags&1){float* dest=reinterpret_cast<float*>(static_cast<uint8_t*>(s.spots.mapped)+world_align(208)*spots++);std::memset(dest,0,208);for(uint32_t j=0;j<4;++j){dest[j*5]=1;dest[16+j*5]=1;}std::memcpy(dest+32,l.position,12);dest[35]=l.range;
            for(uint32_t c=0;c<3;++c)dest[36+c]=l.color[c]*l.intensity;dest[39]=(l.flags&2)?std::bit_cast<float>(l.reserved[0]):1;dest[40]=(l.flags&2)?std::bit_cast<float>(l.reserved[2]):1;dest[41]=(l.flags&2)?std::bit_cast<float>(l.reserved[1]):1;dest[45]=1;dest[47]=l.cone_cosine;std::memcpy(dest+48,l.direction,12);dest[51]=float(this->spots.resolution);if(auto config=find_spot(i)){std::memcpy(dest+16,config->projection,64);for(uint32_t row=0;row<4;++row){dest[16+row*4]=.5f*(config->projection[row*4]+config->projection[row*4+3]);dest[17+row*4]=.5f*(-config->projection[row*4+1]+config->projection[row*4+3]);}}
        }else {float* dest=data+points++*12;transform(l.position,dest);dest[3]=l.range;for(uint32_t c=0;c<3;++c)dest[4+c]=l.color[c]*l.intensity;dest[7]=(l.flags&2)?std::bit_cast<float>(l.reserved[0]):1;dest[8]=(l.flags&2)?std::bit_cast<float>(l.reserved[2]):1;dest[9]=(l.flags&2)?std::bit_cast<float>(l.reserved[1]):1;}}
    check(vmaFlushAllocation(allocator,s.point_lights.memory,0,VK_WHOLE_SIZE),"flush stock point lights");
    light_tiles.points=points;light_tiles.stats.enabled=tiles_active()?1u:0u;light_tiles.stats.dispatches=0;light_tiles.stats.points=points;light_tiles.stats.frame=work.world_frames+1;
    uint32_t tx=(extent.width+15)/16,ty=(extent.height+15)/16,tiles=tx*ty;light_tiles.stats.tiles=tiles;
    if(tiles_active()){prepare_light_tile_storage(s,tiles,points);check(vmaFlushAllocation(allocator,s.spots.memory,0,VK_WHOLE_SIZE),"flush stock spot constants");return;}
    VkBuffer previous_tiles=s.tiles.handle;world_buffer(s.tiles,uint64_t(tiles)*(capacity+1)*4,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);auto* indices=static_cast<uint32_t*>(s.tiles.mapped);
    // The conservative list depends only on tile/point counts and capacity.
    // This slot's persistent buffer keeps it; rewrite only when those change.
    if(!previous_tiles || previous_tiles!=s.tiles.handle || s.tile_list_tiles!=tiles || s.tile_list_points!=points || s.tile_list_capacity!=capacity){
        // Past the per-tile capacity each tile lists the first lights, as the tile shader does.
        uint32_t listed=std::min(points,capacity);for(uint32_t tile=0;tile<tiles;++tile){indices[tile]=listed;for(uint32_t i=0;i<listed;++i)indices[tiles+uint64_t(tile)*capacity+i]=i;}check(vmaFlushAllocation(allocator,s.tiles.memory,0,uint64_t(tiles)*(capacity+1)*4),"flush conservative stock tiled light lists");
        s.tile_list_tiles=tiles;s.tile_list_points=points;s.tile_list_capacity=capacity;}
    check(vmaFlushAllocation(allocator,s.spots.memory,0,VK_WHOLE_SIZE),"flush stock spot constants");
}
VkPipelineLayout native_light_layout(uint32_t id){auto& stage=post.lighting[id-256];return stage.pipeline_layout?stage.pipeline_layout:id>=258?world.spot_pipeline_layout:world.light_pipeline_layout;}
VkDescriptorSet world_light_set(WorldSlot& s,bool spot=false,uint32_t id=UINT32_MAX){
    PostStage* stage=id>=256&&id<260?&post.lighting[id-256]:nullptr;
    auto set=world_set(s,stage&&stage->layout?stage->layout:spot?world.spot_layout:world.light_layout);
    if(stage){for(const auto& resource:stage->catalog)write_stage_catalog(set,id,resource);for(auto binding:stage->bindings)if(binding.first==6)write_stage_extras(set,id);else if(binding.first==257){guest_ensure_samplers();world_write_image(set,257,{},post.point?post.point:guest.samplers[0],true);}}

    world_write_buffer(set,0,s.frame,1280,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,1,s.spots,208,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC);world_write_buffer(set,4,s.glue,352,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);world_write_buffer(set,5,s.dimensions,32,VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);
    world_write_image(set,128,world.gbuffer[3].view);for(uint32_t i=0;i<3;++i)world_write_image(set,129+i,world.gbuffer[i].view);
    // Common.hlsli: t11 (139) is close, t17 (145) is far. Probe
    // capture target zero contains scene geometry; target one excludes it.
    world_write_image(set,138,world.skybox && world.cubes.count(world.skybox)?world.cubes.at(world.skybox).view:world.black.view);world_write_image(set,139,probes.ready?probes.final[0].image.view:world.ambient.view);world_write_image(set,145,probes.ready?probes.final[1].image.view:world.ambient.view);
    world_write_image(set,140,(post.config.flags&1)&&post.ao.image.handle?post.ao.image.view:textures.at(0).image.view);world_write_image(set,143,textures.at(probes.ready?probes.config.brdf:0).image.view);world_write_image(set,147,world.shadows.view);world_write_image(set,152,post.output?post.output->image.view:world.hdr.view);for(uint32_t i=0;i<4;++i)world_write_image(set,148+i,shadow_images[i].view);
    if(spot){world_write_image(set,141,textures.at(0).image.view);world_write_image(set,142,shadow_images[0].view);world_write_image(set,271,{},shadow_sampler,true);}else {world_write_buffer(set,141,s.point_lights,s.point_lights.bytes,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);world_write_buffer(set,142,tiles_active()?s.light_tile_gpu:s.tiles,tiles_active()?s.light_tile_gpu.bytes:s.tiles.bytes,VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);}
    for(uint32_t b:{256u,258u,259u})world_write_image(set,b,{},standard_sampler(b),true);world_write_image(set,260,{},shadow_sampler,true);return set;}
void world_fullscreen(VkCommandBuffer cmd,VkPipeline pipeline,VkDescriptorSet set,VkPipelineLayout layout,uint32_t offset=0,const VkRect2D* scissor=nullptr){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,layout,0,1,&set,1,&offset);VkDeviceSize zero=0;vkCmdBindVertexBuffers(cmd,0,1,&world.quad.handle,&zero);world_viewport(cmd,extent.width,extent.height);if(scissor)vkCmdSetScissor(cmd,0,1,scissor);vkCmdDraw(cmd,3,1,0,0);}
// Screen rectangle that holds every pixel the stock spot shader can write: it clips beyond the range and outside the
// cone, so pixels outside the projected cone bounds only discard. False when the spot is entirely off screen.
// Near or behind the camera the rectangle stays full screen.
bool spot_scissor(const SevkLight& l,VkRect2D& out){
    out={{0,0},{extent.width,extent.height}};
    float d[3]{l.direction[0],l.direction[1],l.direction[2]};float length=std::sqrt(d[0]*d[0]+d[1]*d[1]+d[2]*d[2]);
    if(!(l.range>0)||!(length>1e-6f))return true;for(float& v:d)v/=length;
    float lo[3],hi[3];
    if(l.cone_cosine<=0){for(uint32_t c=0;c<3;++c){lo[c]=l.position[c]-l.range;hi[c]=l.position[c]+l.range;}}
    else{float radial=l.range*std::sqrt(std::max(0.f,1-l.cone_cosine*l.cone_cosine));
        for(uint32_t c=0;c<3;++c){float tip=l.position[c]+d[c]*l.range,r=radial*std::sqrt(std::max(0.f,1-d[c]*d[c]));lo[c]=std::min(l.position[c],tip)-r;hi[c]=std::max(l.position[c],tip)+r;}}
    const float* vp=reinterpret_cast<const float*>(world.current().frame.data())+48;
    float x0=1e30f,y0=1e30f,x1=-1e30f,y1=-1e30f;
    for(uint32_t k=0;k<8;++k){float p[3]{(k&1)?hi[0]:lo[0],(k&2)?hi[1]:lo[1],(k&4)?hi[2]:lo[2]};float clip[4];
        for(uint32_t c=0;c<4;++c)clip[c]=p[0]*vp[c]+p[1]*vp[4+c]+p[2]*vp[8+c]+vp[12+c];
        if(!(clip[3]>1e-3f))return true;float x=clip[0]/clip[3],y=clip[1]/clip[3];x0=std::min(x0,x);x1=std::max(x1,x);y0=std::min(y0,y);y1=std::max(y1,y);}
    // The world viewport flips y: NDC +1 is the top row.
    float w=float(extent.width),h=float(extent.height);
    float left=std::floor((x0*.5f+.5f)*w)-2,right=std::ceil((x1*.5f+.5f)*w)+2,top=std::floor((.5f-y1*.5f)*h)-2,bottom=std::ceil((.5f-y0*.5f)*h)+2;
    left=std::max(left,0.f);top=std::max(top,0.f);right=std::min(right,w);bottom=std::min(bottom,h);
    if(right<=left||bottom<=top)return false;
    out={{int32_t(left),int32_t(top)},{uint32_t(right-left),uint32_t(bottom-top)}};return true;
}
void capture_lighting_stage(VkCommandBuffer cmd,uint32_t stage){
    if(!world.lighting_diagnostics)return;
    if(world.lighting_stage_width!=world.width || world.lighting_stage_height!=world.height || world.lighting_stage_format!=world.hdr_format){
        for(auto& image:world.lighting_stages)retire_image(image);for(auto& image:world.lighting_terms)retire_image(image);world.lighting_stage_width=world.width;world.lighting_stage_height=world.height;world.lighting_stage_format=world.hdr_format;
    }
    auto& target=world.lighting_stages[stage];bool created=!target.handle;
    if(created)target=make_image(world.width,world.height,world.hdr_format,VK_IMAGE_USAGE_TRANSFER_SRC_BIT|VK_IMAGE_USAGE_TRANSFER_DST_BIT|VK_IMAGE_USAGE_SAMPLED_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
    vkCmdEndRendering(cmd);
    barrier(cmd,world.hdr.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT);
    barrier(cmd,target.handle,created?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,created?VK_PIPELINE_STAGE_2_NONE:VK_PIPELINE_STAGE_2_TRANSFER_BIT,created?0:VK_ACCESS_2_TRANSFER_WRITE_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_WRITE_BIT);
    VkImageCopy copy{};copy.srcSubresource=copy.dstSubresource={VK_IMAGE_ASPECT_COLOR_BIT,0,0,1};copy.extent={world.width,world.height,1};vkCmdCopyImage(cmd,world.hdr.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,target.handle,VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,1,&copy);
    barrier(cmd,world.hdr.handle,VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_TRANSFER_BIT,VK_ACCESS_2_TRANSFER_READ_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_READ_BIT|VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
    VkRenderingAttachmentInfo attachment{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};attachment.imageView=world.hdr.view;attachment.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;attachment.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;attachment.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
    VkRenderingInfo info{VK_STRUCTURE_TYPE_RENDERING_INFO};info.renderArea={{0,0},extent};info.layerCount=1;info.colorAttachmentCount=1;info.pColorAttachments=&attachment;vkCmdBeginRendering(cmd,&info);world.lighting_stage_valid|=1u<<stage;
}
void capture_lighting_terms(VkCommandBuffer cmd,VkDescriptorSet lighting){
    if(!world.lighting_diagnostics || !world.lighting_terms_pipeline)return;
    // The preceding stage snapshot establishes current dimensions first.
    vkCmdEndRendering(cmd);std::array<VkRenderingAttachmentInfo,7> attachments{};
    for(uint32_t i=0;i<attachments.size();++i){auto& image=world.lighting_terms[i];bool fresh=!image.handle;
        if(fresh)image=make_image(world.width,world.height,VK_FORMAT_R32G32B32A32_SFLOAT,VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT|VK_IMAGE_USAGE_TRANSFER_SRC_BIT,VK_IMAGE_ASPECT_COLOR_BIT);
        barrier(cmd,image.handle,fresh?VK_IMAGE_LAYOUT_UNDEFINED:VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,fresh?VK_PIPELINE_STAGE_2_NONE:VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,fresh?0:VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);
        auto& a=attachments[i];a.sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;a.imageView=image.view;a.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;a.loadOp=VK_ATTACHMENT_LOAD_OP_DONT_CARE;a.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
    }
    VkRenderingInfo info{VK_STRUCTURE_TYPE_RENDERING_INFO};info.renderArea={{0,0},extent};info.layerCount=1;info.colorAttachmentCount=uint32_t(attachments.size());info.pColorAttachments=attachments.data();vkCmdBeginRendering(cmd,&info);
    if(world.lighting_terms_sampler){lighting=world_light_set(world.slots[slot_index]);world_write_image(lighting,259,{},world.lighting_terms_sampler,true);}
    world_fullscreen(cmd,world.lighting_terms_pipeline,lighting,world.light_pipeline_layout);vkCmdEndRendering(cmd);world.lighting_stage_valid|=0x7f0;
    VkRenderingAttachmentInfo hdr{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};hdr.imageView=world.hdr.view;hdr.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;hdr.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;hdr.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
    info.colorAttachmentCount=1;info.pColorAttachments=&hdr;vkCmdBeginRendering(cmd,&info);
}
void prepare_world_indirect(){
    world.indirect_stats=SevkIndirectStats{sizeof(SevkIndirectStats),SEVK_ABI_VERSION,world.indirect_supported?1u:0u,(world.indirect_supported&&world.indirect_requested)?1u:0u};
    if(!world.indirect_stats.enabled)return;
    world.current().main_selection.clear();world.current().indirect_packets.clear();world.current().indirect_commands.clear();
    for(uint32_t i:world.current().order)if(!(world.current().draws[i].packet.flags&(4096|8192)))world.current().main_selection.push_back(i);
    for(const auto& d:world.current().draws){const auto& p=d.packet;
        bool eligible=world.pipelines[p.pipeline].indirect_safe && world.pipelines[world_base_pipeline(p.pipeline)+32].indirect_safe;
        auto& mesh=*d.geometry;
        bool ordered=world_new_main_ordered()&&world_main_phase(p.pipeline,p.flags)==4;
        world.current().indirect_packets.push_back({p.mesh,(uint64_t)d.material,p.pipeline,mesh.index_count,p.instance_count,d.instance_at,d.object_at,d.object_n,eligible,(uint64_t)mesh.vertices.handle,(uint64_t)mesh.indices.handle,uint32_t(mesh.index_offset/4),int32_t(mesh.vertex_offset/mesh.vertex_stride),mesh.vertex_allocation!=0,p.flags&0x3c000000u,ordered?d.main_order:0u,ordered?d.main_part:0u,d.old_order});}
    for(uint32_t pass=0;pass<=shadow_count;++pass){auto& plan=world.current().indirect_plans[pass];
        const auto& selection=pass==0?world.current().main_selection:world.current().cascade_casters[pass-1];
        plan.build(selection,world.current().indirect_packets,world.retained_objects?world.object_records.data:world.current().draw_objects,world.indirect_limit);
        world.current().indirect_bases[pass]=uint32_t(world.current().indirect_commands.size());
        world.current().indirect_commands.insert(world.current().indirect_commands.end(),plan.commands.begin(),plan.commands.end());}
    world.indirect_stats.prepared_commands=uint32_t(world.current().indirect_commands.size());
    if(!world.current().indirect_commands.empty()){auto& buffer=world.indirect_buffers[slot_index];uint64_t bytes=world.current().indirect_commands.size()*sizeof(WorldIndirectPlan::Command);
        world_buffer(buffer,bytes,VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT);std::memcpy(buffer.mapped,world.current().indirect_commands.data(),bytes);
        check(vmaFlushAllocation(allocator,buffer.memory,0,bytes),"flush fenced world indirect commands");}
}
// Voxel draw-index frame state (SE_VULKAN_VOXEL_INDEXED=1): this frame's emission tables uploaded to the slot's
// command buffer and set 3 naming its object buffer. Workers read them; the counters are summed by recording.
bool voxel_indexed_frame=false;std::atomic<uint32_t> voxel_indexed_runs{0},voxel_indexed_draws{0},voxel_indexed_fallbacks{0};
void prepare_voxel_indexed(WorldSlot& slot){
    voxel_indexed_frame=false;world.voxel_objects_set=VK_NULL_HANDLE;
    const auto& cur=world.current();
    if(!world.voxel_indexed_requested||cur.voxel_commands.empty()||!world.voxel_indexed_layout||!(world.pipelines[20].indexed||world.pipelines[21].indexed))return;
    if(uint64_t(cur.voxel_first)+cur.voxel_commands.size()!=cur.draws.size()||cur.voxel_run_end.size()!=cur.voxel_commands.size()){record_count("voxel indexed stale tables",1.0);return;}
    auto& buffer=world.voxel_commands[slot_index];uint64_t bytes=cur.voxel_commands.size()*sizeof(WorldIndirectPlan::Command);
    world_buffer(buffer,bytes,VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT);std::memcpy(buffer.mapped,cur.voxel_commands.data(),bytes);
    check(vmaFlushAllocation(allocator,buffer.memory,0,bytes),"flush voxel indexed commands");
    // The twin binds the object buffer whole as one storage range: a frame whose objects pass maxStorageBufferRange
    // keeps the per-draw path (voxel_indexed_frame stays false).
    const uint64_t used=world.retained_objects?world.object_records.data.size():cur.draw_objects.size();
    if(used>world_storage_range){record_count("voxel indexed past storage range",1.0);return;}
    auto set=world_set(slot,world.voxel_objects_layout);world_write_buffer(set,128,slot.objects,std::min(slot.objects.bytes,world_storage_range),VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);
    world.voxel_objects_set=set;voxel_indexed_frame=true;
}
// Resident voxel main view (default; SE_VULKAN_VOXEL_BINDLESS=0 turns it off): uploads this frame's bucket streams and refreshes the slot's
// set 3: binding 128 the frame's object buffer, 129 every bindless group's three arrays (slot*3+role; free slots repeat
// a live array: the binding is fully read), 130 their constant blocks, copied from host copies when a group changed.
// The resident cascades' stream goes to its own buffer; it runs before the cascade caster lists, which drop the
// resident draws' cascades only once voxel_shadow_frame is set.
bool voxel_resident_frame=false,voxel_shadow_frame=false;
void prepare_voxel_resident(WorldSlot& slot){
    voxel_resident_frame=false;voxel_shadow_frame=false;const auto& cur=world.current();
    bool main=world.voxel_resident_requested&&!cur.voxel_resident_buckets.empty()&&!cur.voxel_resident_commands.empty();
    bool shadows=world.voxel_shadow_requested&&!cur.voxel_shadow_buckets.empty()&&!cur.voxel_shadow_commands.empty();
    if(main&&(cur.voxel_resident_set_draw>=cur.draws.size()||cur.voxel_resident_draws.size()!=cur.voxel_resident_commands.size())){record_count("voxel resident stale tables",1.0);main=false;}
    if(shadows&&(cur.voxel_shadow_set_draw>=cur.draws.size()||cur.voxel_shadow_draws.size()!=cur.voxel_shadow_commands.size())){record_count("voxel shadow stale tables",1.0);shadows=false;}
    if(!main&&!shadows)return;
    if(!world.voxel_resident_pool){VkDescriptorPoolSize sizes[]{{VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,4},{VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,2*3*128},{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,2*128}};
        VkDescriptorPoolCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};info.maxSets=2;info.poolSizeCount=3;info.pPoolSizes=sizes;check(vkCreateDescriptorPool(device,&info,nullptr,&world.voxel_resident_pool),"create voxel resident pool");
        VkDescriptorSetLayout layouts[2]{world.voxel_objects_layout,world.voxel_objects_layout};VkDescriptorSetAllocateInfo a{VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO};a.descriptorPool=world.voxel_resident_pool;a.descriptorSetCount=2;a.pSetLayouts=layouts;
        check(vkAllocateDescriptorSets(device,&a,world.voxel_resident_sets),"allocate voxel resident sets");}
    const VkDescriptorSet set=world.voxel_resident_sets[slot_index];
    if(world.voxel_resident_versions[slot_index]!=world.voxel_bindless_version){
        VkImageView fallback=VK_NULL_HANDLE;
        for(uint64_t id:world.voxel_bindless_ids){if(!id)continue;auto m=world.voxel_materials.find(id);if(m==world.voxel_materials.end())continue;auto a=world.arrays.find(m->second.arrays[0]);if(a!=world.arrays.end()){fallback=a->second.view;break;}}
        if(!fallback){record_count("voxel resident without arrays",1.0);return;}
        auto& constants=world.voxel_resident_constants[slot_index];const uint64_t bytes=uint64_t(128)*30720;
        if(!constants.handle||constants.bytes<bytes){world_buffer(constants,bytes,VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT);world.voxel_resident_stamps[slot_index].fill(0);}
        std::vector<VkDescriptorImageInfo> images(3*128,VkDescriptorImageInfo{VK_NULL_HANDLE,fallback,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL});
        for(uint32_t k=0;k<128;++k){uint64_t id=world.voxel_bindless_ids[k];if(!id)continue;auto m=world.voxel_materials.find(id);if(m==world.voxel_materials.end())continue;
            for(uint32_t role=0;role<3;++role){auto a=world.arrays.find(m->second.arrays[role]);if(a!=world.arrays.end())images[k*3+role].imageView=a->second.view;}
            if(world.voxel_resident_stamps[slot_index][k]!=m->second.stamp&&m->second.host.size()==30720){std::memcpy(static_cast<uint8_t*>(constants.mapped)+uint64_t(k)*30720,m->second.host.data(),30720);world.voxel_resident_stamps[slot_index][k]=m->second.stamp;}}
        check(vmaFlushAllocation(allocator,constants.memory,0,VK_WHOLE_SIZE),"flush voxel resident constants");
        VkWriteDescriptorSet w{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};w.dstSet=set;w.dstBinding=129;w.descriptorCount=uint32_t(images.size());w.descriptorType=VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;w.pImageInfo=images.data();vkUpdateDescriptorSets(device,1,&w,0,nullptr);
        // One uniform block per group (30,720 is a multiple of every allowed minUniformBufferOffsetAlignment).
        std::vector<VkDescriptorBufferInfo> blocks(128);for(uint32_t k=0;k<128;++k)blocks[k]={constants.handle,uint64_t(k)*30720,30720};
        VkWriteDescriptorSet u{VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET};u.dstSet=set;u.dstBinding=6;u.descriptorCount=128;u.descriptorType=VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER;u.pBufferInfo=blocks.data();vkUpdateDescriptorSets(device,1,&u,0,nullptr);
        world.voxel_resident_versions[slot_index]=world.voxel_bindless_version;}
    auto upload=[&](Buffer& stream,const std::vector<WorldIndirectPlan::Command>& commands,const char* what){const uint64_t bytes=commands.size()*sizeof(WorldIndirectPlan::Command);
        world_buffer(stream,bytes,VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT);std::memcpy(stream.mapped,commands.data(),bytes);check(vmaFlushAllocation(allocator,stream.memory,0,bytes),what);};
    if(main)upload(world.voxel_resident_streams[slot_index],cur.voxel_resident_commands,"flush voxel resident commands");
    if(shadows)upload(world.voxel_shadow_streams[slot_index],cur.voxel_shadow_commands,"flush voxel shadow commands");
    // Resident draws read objects below min(2^28, maxStorageBufferRange) only (emit_voxels_into), so the binding is
    // clamped to the device range; the buffer itself grows past it with the frame.
    world_write_buffer(set,128,slot.objects,std::min(slot.objects.bytes,world_storage_range),VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);
    // Velocity twins read the matrix rows (bytes 48-95) of last frame's object block at the same offset, and only when
    // the frame has motion history (matching draw signatures), so any valid buffer serves otherwise. The rows are copied
    // into this slot: the other slot's next frame waits only for its own older frame, so it may rewrite or free its
    // object buffer while this frame still reads it.
    Buffer* rows=&slot.objects;
    bool velocity=false;if(main)for(const auto& b:cur.voxel_resident_buckets)velocity|=b.count&&b.pipeline<world.pipelines.size()&&world.pipelines[b.pipeline].velocity;
    if(velocity){const auto& previous=world.slots[(slot_index+1)%world.slots.size()].host_objects;constexpr uint64_t row_at=48,row_bytes=48;
        uint64_t end=0;for(uint32_t i:cur.voxel_resident_draws){const uint64_t to=uint64_t(cur.draws[i].object_at)+row_at+row_bytes;if(to<=previous.size())end=std::max(end,to);}
        if(end&&end<=world_storage_range){auto& copy=world.voxel_previous_objects[slot_index];world_buffer(copy,end,VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);
            uint64_t last=UINT64_MAX;for(uint32_t i:cur.voxel_resident_draws){const uint64_t at=uint64_t(cur.draws[i].object_at)+row_at;if(at==last||at+row_bytes>previous.size())continue;last=at;
                std::memcpy(static_cast<uint8_t*>(copy.mapped)+at,previous.data()+at,row_bytes);} // a cell's parts share one block
            check(vmaFlushAllocation(allocator,copy.memory,0,end),"flush previous voxel rows");rows=&copy;}}
    world_write_buffer(set,131,*rows,std::min(rows->bytes,world_storage_range),VK_DESCRIPTOR_TYPE_STORAGE_BUFFER);
    voxel_resident_frame=main;voxel_shadow_frame=shadows;
}
// Records the resident buckets: one indirect draw per bucket (split at maxDrawIndirectCount). Set 0 is any voxel draw's
// material set (frame, samplers, random texture; the twin reads no per-draw material from it). A G-buffer pass other
// than the twins' three targets, or a missing twin, records the same parts through the per-draw path.
std::atomic<uint32_t> voxel_resident_calls{0},voxel_resident_parts{0},voxel_resident_fallbacks{0};
uint32_t record_voxel_resident(VkCommandBuffer cmd,WorldSlot& slot,uint32_t color_count){
    if(!voxel_resident_frame)return 0;const auto& cur=world.current();
    // Stock twins draw in any G-buffer pass (unused attachments in the velocity pass); velocity twins (a pack's velocity
    // voxel owner) need the velocity pass and its prepared frame entry.
    bool twins=color_count==3||(color_count>3&&gbuffer_velocity_supported);for(const auto& b:cur.voxel_resident_buckets){if(b.pipeline>=world.pipelines.size()){twins=false;break;}const auto& p=world.pipelines[b.pipeline];
        twins=twins&&p.indexed&&(!p.velocity||(color_count>3&&gbuffer_velocity.frame&&gbuffer_velocity.voxel_resident&&world.voxel_velocity_layout));}
    frame_mark("gbuffer voxels");
    if(!twins){voxel_resident_fallbacks.fetch_add(1,std::memory_order_relaxed);
        std::vector<uint32_t> selection(cur.voxel_resident_draws);std::sort(selection.begin(),selection.end());
        return record_world_selection(cmd,slot,selection,-1).commands;}
    const VkDescriptorSet material=cur.materials[cur.voxel_resident_set_draw];const uint32_t zero[2]{0,0};
    // Set 2 differs between the stock and velocity twin layouts, so a change of layout rebinds sets 0, 2 and 3.
    VkPipelineLayout layout=VK_NULL_HANDLE;
    auto bind=[&](bool velocity){VkPipelineLayout want=velocity?world.voxel_velocity_layout:world.voxel_indexed_layout;if(want==layout)return;layout=want;
        vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,layout,0,1,&material,2,zero);
        if(velocity){const uint32_t offsets[2]{gbuffer_velocity.voxel_offset,0};vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,layout,2,1,&gbuffer_velocity.set,2,offsets);}
        vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,layout,3,1,&world.voxel_resident_sets[slot_index],0,nullptr);};
    uint32_t calls=0;VkPipeline bound=VK_NULL_HANDLE;VkBuffer vb=VK_NULL_HANDLE,ib=VK_NULL_HANDLE;
    for(int pass=0;pass<2;++pass)for(const auto& b:cur.voxel_resident_buckets){if(b.early!=(pass==0)||!b.count)continue;
        const auto& p=world.pipelines[b.pipeline];VkPipeline handle=b.early&&p.indexed_early?p.indexed_early:p.indexed;bind(p.velocity);
        if(handle!=bound){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,handle);bound=handle;}
        if(vb!=b.vertices){const VkDeviceSize at0=0;vkCmdBindVertexBuffers(cmd,0,1,&b.vertices,&at0);vb=b.vertices;}
        if(ib!=b.indices){vkCmdBindIndexBuffer(cmd,b.indices,0,VK_INDEX_TYPE_UINT32);ib=b.indices;}
        for(uint32_t done=0;done<b.count;){uint32_t part=std::min(b.count-done,world.indirect_limit);
            vkCmdDrawIndexedIndirect(cmd,world.voxel_resident_streams[slot_index].handle,uint64_t(b.first+done)*sizeof(WorldIndirectPlan::Command),part,sizeof(WorldIndirectPlan::Command));done+=part;++calls;}
        geometry_note_execution(b.pipeline);}
    voxel_resident_calls.fetch_add(calls,std::memory_order_relaxed);voxel_resident_parts.fetch_add(uint32_t(cur.voxel_resident_commands.size()),std::memory_order_relaxed);
    return calls;
}
struct GeometryRecordCounts{uint32_t commands{},groups{},packets{};};
// Records cascade c's resident voxel buckets (cascade workers or the recording thread): one indirect draw per bucket
// through the shadow twin, set 0 any resident cascade draw's material set at the cascade's projection offset (the twin
// reads frame, projection, samplers and dither from it), set 3 the slot's objects. A bucket whose twin went missing
// records its parts through the per-draw path. Depth-only draws: their order within the cascade does not change it.
std::atomic<uint32_t> voxel_shadow_calls{0},voxel_shadow_parts{0},voxel_shadow_fallbacks{0};
uint32_t record_voxel_shadow_resident(VkCommandBuffer cmd,WorldSlot& slot,uint32_t c){
    if(!voxel_shadow_frame)return 0;const auto& cur=world.current();
    const bool stock=c<8&&shadow_pass_constants_provided;bool bound_sets=false;VkPipeline bound=VK_NULL_HANDLE;VkBuffer vb=VK_NULL_HANDLE,ib=VK_NULL_HANDLE;uint32_t calls=0,parts=0;std::vector<uint32_t> fallback;
    for(const auto& b:cur.voxel_shadow_buckets){if(b.cascade!=c||!b.count)continue;
        const VkPipeline handle=b.pipeline<world.pipelines.size()?(stock?world.pipelines[b.pipeline].indexed_cascade:world.pipelines[b.pipeline].indexed):VK_NULL_HANDLE;
        if(!handle){fallback.insert(fallback.end(),cur.voxel_shadow_draws.begin()+b.first,cur.voxel_shadow_draws.begin()+b.first+b.count);continue;}
        if(!bound_sets){const VkDescriptorSet material=cur.materials[cur.voxel_shadow_set_draw];const uint32_t offsets[2]{static_cast<uint32_t>(world_align(64)*(c+1)),0};
            vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.voxel_indexed_layout,0,1,&material,2,offsets);
            vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.voxel_indexed_layout,3,1,&world.voxel_resident_sets[slot_index],0,nullptr);bound_sets=true;}
        if(handle!=bound){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,handle);bound=handle;}
        if(vb!=b.vertices){const VkDeviceSize at0=0;vkCmdBindVertexBuffers(cmd,0,1,&b.vertices,&at0);vb=b.vertices;}
        if(ib!=b.indices){vkCmdBindIndexBuffer(cmd,b.indices,0,VK_INDEX_TYPE_UINT32);ib=b.indices;}
        for(uint32_t done=0;done<b.count;){uint32_t part=std::min(b.count-done,world.indirect_limit);
            vkCmdDrawIndexedIndirect(cmd,world.voxel_shadow_streams[slot_index].handle,uint64_t(b.first+done)*sizeof(WorldIndirectPlan::Command),part,sizeof(WorldIndirectPlan::Command));done+=part;++calls;}
        parts+=b.count;geometry_note_execution(b.pipeline);}
    if(!fallback.empty()){voxel_shadow_fallbacks.fetch_add(1,std::memory_order_relaxed);std::sort(fallback.begin(),fallback.end());calls+=record_world_selection(cmd,slot,fallback,int(c),nullptr,0,false,-1,0,UINT32_MAX).commands;}
    voxel_shadow_calls.fetch_add(calls,std::memory_order_relaxed);voxel_shadow_parts.fetch_add(parts,std::memory_order_relaxed);
    return calls;
}
bool voxel_page_draws=env_flag("SE_VULKAN_VOXEL_PAGE_DRAWS",true);
GeometryRecordCounts record_world_selection(VkCommandBuffer cmd,WorldSlot& slot,std::span<const uint32_t> selection,int cascade,const WorldIndirectPlan* plan=nullptr,uint32_t base=0,bool decals=false,int main_phase=-1,uint32_t run_begin=0,uint32_t run_end=UINT32_MAX){
    critical_profile::Scope critical_geometry(cascade<0?critical_profile::MainRecord:critical_profile::CascadeOwner);
    GeometryRecordCounts counts{};bool voxel_marker=false;static const bool debug_voxel_scissor=env_flag("SE_VULKAN_DEBUG_VOXEL_SCISSOR",false);bool debug_scissor_small=false;
    const auto& object_offsets=world.current().object_offsets;const auto& instance_offsets=world.current().instance_offsets;const auto& materials=world.current().materials;
    struct BindCache{VkPipeline pipe{};VkDescriptorSet set{};uint32_t offset0=~0u,offset1=~0u,streams{},instance{};VkBuffer vertex{},index{};VkDeviceSize vertex_at{},index_at{};WorldRasterCache raster{};} cache{};
    auto emit=[&](uint32_t i,int cascade,uint32_t indirect_count=0,uint32_t command_start=0){const auto& draw=world.current().draws[i];const auto& p=world.pipelines[cascade<0?draw.packet.pipeline:world_base_pipeline(draw.packet.pipeline)+32];if(cascade<0 && world_voxel(draw.packet.pipeline) && !voxel_marker){frame_mark("gbuffer voxels");voxel_marker=true;}auto& mesh=*draw.geometry;uint32_t offsets[]{cascade<0?0:static_cast<uint32_t>(world_align(64)*(cascade+1)),object_offsets[i]};
        if(cascade<0 && (main_phase>=0?world_main_phase(draw.packet.pipeline,draw.packet.flags)!=uint32_t(main_phase):world_mesh_decal(draw.packet.pipeline)!=decals))return;
        VkPipeline handle=cascade>=0 && cascade<8 && shadow_pass_constants_provided?p.stock_cascade:p.handle;if(cascade<0&&p.early&&draw.undithered)handle=p.early;if(!handle)throw std::runtime_error("stock shadow rasterizer unavailable");
        if(cache.pipe!=handle){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,handle);cache.pipe=handle;if(world_voxel(draw.packet.pipeline))cache.raster.valid=false;}
        if(!world_voxel(draw.packet.pipeline))world_model_raster(cmd,draw.packet.pipeline,draw.packet.flags,cascade>=0,cascade>=0 && cascade<8 && shadow_pass_constants_provided?VK_CULL_MODE_BACK_BIT:VK_CULL_MODE_NONE,cascade>=0 && cascade<8 && shadow_pass_constants_provided,&cache.raster);
        if(cache.set!=materials[i]||cache.offset0!=offsets[0]||cache.offset1!=offsets[1]){vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.material_pipeline_layout,0,1,&materials[i],2,offsets);cache.set=materials[i];cache.offset0=offsets[0];cache.offset1=offsets[1];}
        if(cascade<0&&p.velocity){uint32_t velocity_offsets[2]{};velocity_offsets[0]=gbuffer_velocity_draw(slot,draw,velocity_offsets[1]);vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,gbuffer_velocity.pipeline_layout,2,1,&gbuffer_velocity.set,2,velocity_offsets);}
        uint32_t streams=p.type>=2?2u:1u,instance=streams>1&&!indirect_count?instance_offsets[i]:0u;
        // Paged voxel meshes bind their page once and draw at their offsets, so consecutive cells on one page keep the
        // bound buffers (SE_VULKAN_VOXEL_PAGE_DRAWS=0 binds each mesh at its offset).
        bool paged=voxel_page_draws&&!indirect_count&&streams==1&&mesh.vertex_allocation&&mesh.index_allocation&&mesh.vertex_stride&&world_voxel(draw.packet.pipeline);
        VkDeviceSize vertex_at=indirect_count||paged?0:mesh.vertex_offset,index_at=indirect_count||paged?0:mesh.index_offset;
        if(cache.vertex!=mesh.vertices.handle||cache.index!=mesh.indices.handle||cache.streams!=streams||cache.instance!=instance||cache.vertex_at!=vertex_at||cache.index_at!=index_at){VkBuffer buffers[]{mesh.vertices.handle,slot.instances.handle};VkDeviceSize positions[]{vertex_at,instance};vkCmdBindVertexBuffers(cmd,0,streams,buffers,positions);vkCmdBindIndexBuffer(cmd,mesh.indices.handle,index_at,VK_INDEX_TYPE_UINT32);cache.vertex=mesh.vertices.handle;cache.index=mesh.indices.handle;cache.streams=streams;cache.instance=instance;cache.vertex_at=vertex_at;cache.index_at=index_at;}
        // SE_VULKAN_DEBUG_VOXEL_SCISSOR=1 (diagnostic): main voxel draws keep their vertex and per-draw work but shade
        // one pixel, so GPU pass timing separates their pixel cost from the rest.
        if(debug_voxel_scissor&&cascade<0){bool voxel=world_voxel(draw.packet.pipeline);if(voxel!=debug_scissor_small){VkRect2D r{{0,0},voxel?VkExtent2D{1,1}:VkExtent2D{16384,16384}};vkCmdSetScissor(cmd,0,1,&r);debug_scissor_small=voxel;}}
        if(indirect_count){vkCmdDrawIndexedIndirect(cmd,world.indirect_buffers[slot_index].handle,uint64_t(command_start)*sizeof(WorldIndirectPlan::Command),indirect_count,sizeof(WorldIndirectPlan::Command));counts.packets+=indirect_count;++counts.groups;}
        else if(paged)vkCmdDrawIndexed(cmd,mesh.index_count,draw.packet.instance_count,uint32_t(mesh.index_offset/4),int32_t(mesh.vertex_offset/mesh.vertex_stride),0);
        else vkCmdDrawIndexed(cmd,mesh.index_count,draw.packet.instance_count,0,0,0);
        geometry_note_execution(cascade<0?draw.packet.pipeline:world_base_pipeline(draw.packet.pipeline)+32);
        ++counts.commands;};

    if(plan){for(uint32_t r=run_begin;r<std::min(run_end,uint32_t(plan->runs.size()));++r){const auto& run=plan->runs[r];emit(selection[run.selection_start],cascade,run.indirect?run.packet_count:0,base+run.command_start);}}
    else for(size_t s=0;s<selection.size();){
        // Voxel draw-index runs: consecutive main-selection voxel draws of one run (same key, same material set) become
        // one indirect draw of their emission commands; anything else takes the per-draw path.
        if(cascade<0&&voxel_indexed_frame&&!debug_voxel_scissor){uint32_t i=selection[s];const auto& cur=world.current();const auto& draw=cur.draws[i];
            uint32_t k=i-cur.voxel_first;
            if(i>=cur.voxel_first&&k<cur.voxel_run_end.size()&&cur.voxel_run_end[k]!=UINT32_MAX&&world_voxel(draw.packet.pipeline)&&
               (main_phase>=0?world_main_phase(draw.packet.pipeline,draw.packet.flags)==uint32_t(main_phase):world_mesh_decal(draw.packet.pipeline)==decals)){
                const auto& p=world.pipelines[draw.packet.pipeline];bool early=p.early&&draw.undithered;VkPipeline handle=early?p.indexed_early:p.indexed;
                if(handle&&!p.velocity){
                    const uint32_t bound=cur.voxel_first+cur.voxel_run_end[k];const VkDescriptorSet set=materials[i];
                    size_t t=s+1;while(t<selection.size()&&selection[t]>selection[t-1]&&selection[t]<=bound&&materials[selection[t]]==set)++t;
                    const uint32_t last=selection[t-1],count=last-i+1;
                    if(!voxel_marker){frame_mark("gbuffer voxels");voxel_marker=true;}
                    if(cache.pipe!=handle){vkCmdBindPipeline(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,handle);cache.pipe=handle;cache.raster.valid=false;}
                    // Set 0 through the twin layout (compatible for set 0); binding 2 is unread, offset 0.
                    const uint32_t zero_offsets[2]{0,0};if(cache.set!=set||cache.offset0!=0||cache.offset1!=0){vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.voxel_indexed_layout,0,1,&set,2,zero_offsets);cache.set=set;cache.offset0=0;cache.offset1=0;}
                    vkCmdBindDescriptorSets(cmd,VK_PIPELINE_BIND_POINT_GRAPHICS,world.voxel_indexed_layout,3,1,&world.voxel_objects_set,0,nullptr);
                    const auto& mesh=*draw.geometry;
                    if(cache.vertex!=mesh.vertices.handle||cache.index!=mesh.indices.handle||cache.streams!=1||cache.vertex_at!=0||cache.index_at!=0){const VkDeviceSize at0=0;vkCmdBindVertexBuffers(cmd,0,1,&mesh.vertices.handle,&at0);vkCmdBindIndexBuffer(cmd,mesh.indices.handle,0,VK_INDEX_TYPE_UINT32);cache.vertex=mesh.vertices.handle;cache.index=mesh.indices.handle;cache.streams=1;cache.instance=0;cache.vertex_at=0;cache.index_at=0;}
                    for(uint32_t done=0;done<count;){uint32_t part=std::min(count-done,world.indirect_limit);
                        vkCmdDrawIndexedIndirect(cmd,world.voxel_commands[slot_index].handle,uint64_t(k+done)*sizeof(WorldIndirectPlan::Command),part,sizeof(WorldIndirectPlan::Command));done+=part;++counts.commands;}
                    geometry_note_execution(draw.packet.pipeline);
                    voxel_indexed_runs.fetch_add(1,std::memory_order_relaxed);voxel_indexed_draws.fetch_add(uint32_t(t-s),std::memory_order_relaxed);
                    s=t;continue;}
                voxel_indexed_fallbacks.fetch_add(1,std::memory_order_relaxed);}}
        emit(selection[s],cascade);++s;}
    if(debug_scissor_small){VkRect2D r{{0,0},{16384,16384}};vkCmdSetScissor(cmd,0,1,&r);}
    return counts;
}
// OLD main: managed draws and GPU-resident stock batches of one stock phase, in stock old-part order.
struct OldMainEntry{SevkOldPartOrder order;uint32_t kind,index;};
struct OldMainCounts{uint64_t commands{},groups{},packets{};};
// A phase recorded ahead on workers (start_old_main_ahead); record_old_main joins and executes it.
struct OldMainAhead{bool active{};uint32_t workers{},color_count{};std::vector<OldMainEntry> entries;std::array<VkCommandBuffer,4> secondaries{};std::array<OldMainCounts,4> counts{};sevk_jobs::Group jobs;};
std::array<OldMainAhead,4> old_main_ahead;bool main_selection_ahead=false;
static bool old_entry_less(const OldMainEntry& a,const OldMainEntry& b){if(a.order.valid!=b.order.valid)return a.order.valid<b.order.valid;return a.order.valid&&a.order.key<b.order.key;}
uint64_t old_main_merge_fallbacks=0;
void old_main_entries(uint32_t phase,std::vector<OldMainEntry>& entries){entries.clear();
    const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    auto managed=[&](uint32_t draw,uint32_t index){const auto& d=world.current().draws[draw];if(world_main_phase(d.packet.pipeline,d.packet.flags)==phase)entries.push_back({d.old_order,0,index});};
    if(plan){for(uint32_t i=0;i<plan->runs.size();i++)managed(selection[plan->runs[i].selection_start],i);}else for(uint32_t i=0;i<selection.size();i++)managed(selection[i],i);
    auto& r=opaque_reference;
    if(opaque_stock.ready&&r.frame_ready){uint32_t view=gpu_resident.published?gpu_resident.view_map[0]:0;if(view<r.view_count&&(r.views[view].flags&1)){
        uint32_t count=r.view_batches?uint32_t(r.recording_batches.at(view).size()):uint32_t(opaque_stock.batches.size());
        for(uint32_t n=0;n<count;n++){uint32_t b=r.view_batches?r.recording_batches[view][n]:n;const auto& input=opaque_stock.batches[b].input;
            if(!input.old||main_geometry_phase(true,world_cutout(input.main_pipeline),world_cutout(input.main_pipeline)?world_decal_technique_order(input.main_pipeline):0u)!=phase)continue;
            entries.push_back({gpu_resident.published?gpu_resident.upload.source.batches.at(b).old_order:SevkOldPartOrder{},1,b});}
    }}
    std::stable_sort(entries.begin(),entries.end(),old_entry_less);
}
// All four phases in one pass (SE_VULKAN_OLD_MAIN_MERGE=0 builds each phase alone): the selection follows the draw
// sort, which within a stock phase orders by key validity and key exactly as old_entry_less does, so each phase's
// managed entries arrive sorted. Only the GPU-resident batches are sorted, then merged in stably after them, which is
// the order stable_sort gave the whole list. A managed list that is not sorted falls back to stable_sort.
void old_main_entries_all(const std::array<std::vector<OldMainEntry>*,4>& out){
    static const bool merged=env_flag("SE_VULKAN_OLD_MAIN_MERGE",true);
    if(!merged){for(uint32_t p=0;p<4;++p)old_main_entries(p,*out[p]);return;}
    for(auto* entries:out)entries->clear();
    const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    auto managed=[&](uint32_t draw,uint32_t index){const auto& d=world.current().draws[draw];uint32_t phase=world_main_phase(d.packet.pipeline,d.packet.flags);if(phase<4)out[phase]->push_back({d.old_order,0,index});};
    if(plan){for(uint32_t i=0;i<plan->runs.size();i++)managed(selection[plan->runs[i].selection_start],i);}else for(uint32_t i=0;i<selection.size();i++)managed(selection[i],i);
    std::array<size_t,4> managed_count{};for(uint32_t p=0;p<4;++p)managed_count[p]=out[p]->size();cpu_lap("old main entries stock");
    auto& r=opaque_reference;
    if(opaque_stock.ready&&r.frame_ready){uint32_t view=gpu_resident.published?gpu_resident.view_map[0]:0;if(view<r.view_count&&(r.views[view].flags&1)){
        uint32_t count=r.view_batches?uint32_t(r.recording_batches.at(view).size()):uint32_t(opaque_stock.batches.size());
        for(uint32_t n=0;n<count;n++){uint32_t b=r.view_batches?r.recording_batches[view][n]:n;const auto& input=opaque_stock.batches[b].input;if(!input.old)continue;
            uint32_t phase=main_geometry_phase(true,world_cutout(input.main_pipeline),world_cutout(input.main_pipeline)?world_decal_technique_order(input.main_pipeline):0u);if(phase>=4)continue;
            out[phase]->push_back({gpu_resident.published?gpu_resident.upload.source.batches.at(b).old_order:SevkOldPartOrder{},1,b});}
    }}
    cpu_lap("old main entries merge");for(uint32_t p=0;p<4;++p){auto& entries=*out[p];auto middle=entries.begin()+ptrdiff_t(managed_count[p]);
        if(!std::is_sorted(entries.begin(),middle,old_entry_less)){++old_main_merge_fallbacks;std::stable_sort(entries.begin(),entries.end(),old_entry_less);continue;}
        std::stable_sort(middle,entries.end(),old_entry_less);std::inplace_merge(entries.begin(),middle,entries.end(),old_entry_less);}
    static const bool verify=env_flag("SE_VULKAN_OLD_MAIN_MERGE_CHECK",false);
    if(verify){std::vector<OldMainEntry> expected;for(uint32_t p=0;p<4;++p){old_main_entries(p,expected);const auto& got=*out[p];
        bool same=expected.size()==got.size();for(size_t i=0;same&&i<got.size();++i)same=expected[i].kind==got[i].kind&&expected[i].index==got[i].index&&expected[i].order.valid==got[i].order.valid&&expected[i].order.key==got[i].order.key;
        if(!same)throw std::runtime_error("merged old main entries differ from the per-phase build");}}
}
// Records entries [begin,end) into target. A managed run split at a range boundary records the same draws in the same
// order.
OldMainCounts record_old_range(VkCommandBuffer target,WorldSlot& slot,uint32_t phase,const std::vector<OldMainEntry>& entries,uint32_t begin,uint32_t end_entry,VkDescriptorSet indexed_set=VK_NULL_HANDLE){
    const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    OldMainCounts counts;StockBinding bound;
    // GPU pass timing: mark switches between managed draws and GPU-resident stock batches (at most 24 a phase, so the
    // frame's timestamp budget still reaches "frame end").
    uint32_t last_kind=~0u,switches=0;
    for(uint32_t i=begin;i<end_entry;){const auto& entry=entries[i];
        if(gpu_pass.pool&&entry.kind!=last_kind&&switches<24){last_kind=entry.kind;++switches;frame_mark(entry.kind?"gbuffer old stock batches":"gbuffer old managed");}
        if(entry.kind==0){bound={};uint32_t end=i+1;while(end<end_entry&&entries[end].kind==0&&entries[end].index==entries[end-1].index+1)end++;
            auto count=plan?record_world_selection(target,slot,selection,-1,plan,world.current().indirect_bases[0],false,int(phase),entry.index,entries[end-1].index+1):record_world_selection(target,slot,std::span(selection).subspan(entry.index,end-i),-1,nullptr,0,false,int(phase));
            counts.commands+=count.commands;counts.groups+=count.groups;counts.packets+=count.packets;i=end;
        }else{counts.commands+=record_opaque_stock_view(target,slot,0,false,nullptr,nullptr,0,nullptr,int(phase),entry.index,&indexed_set,&bound);i++;}}
    return counts;
}
void add_old_counts(const OldMainCounts& c){performance.main_commands+=uint32_t(c.commands);world.indirect_stats.main_groups+=uint32_t(c.groups);world.indirect_stats.grouped_draws+=uint32_t(c.packets);}
bool old_main_voxels(const std::vector<OldMainEntry>& entries){const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    return std::any_of(entries.begin(),entries.end(),[&](const OldMainEntry& e){return e.kind==0&&world_voxel(world.current().draws[plan?selection[plan->runs[e.index].selection_start]:selection[e.index]].packet.pipeline);});}
// A phase with many entries (the planet's voxel cells: about 1,500) records on workers into secondaries, executed in
// order, as DX11 records its passes on deferred contexts. Stock batches share one set prepared on this thread, as in
// NEW main. GPU pass timing keeps the inline marks. SE_VULKAN_PARALLEL_OLD_MAIN=0 records inline. Recorded ahead, every
// range goes to a worker; at the G-buffer this thread records the first.
uint32_t old_main_worker_count(const std::vector<OldMainEntry>& entries,bool ahead){
    static const bool old_parallel=env_flag("SE_VULKAN_PARALLEL_OLD_MAIN",true);
    static const bool stock_parallel=env_flag("SE_VULKAN_GPU_OPAQUE_PARALLEL_MAIN",true);
    bool stock=std::any_of(entries.begin(),entries.end(),[](const OldMainEntry& e){return e.kind!=0;});
    if(!old_parallel||!parallel_main||gpu_pass.pool||(stock&&!stock_parallel)||entries.size()<384)return 0;
    return std::min<uint32_t>(4,std::min<uint32_t>(uint32_t(entries.size()/192),sevk_jobs::shared().worker_count()+(ahead?0u:1u)));
}
VkCommandBuffer old_main_secondary(uint32_t k,uint32_t use){auto& pool=world.old_main_pools[slot_index][k];
    // This slot's previous frame has completed; a pool made now has nothing to reset.
    if(!pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=queue_family;check(vkCreateCommandPool(device,&info,nullptr,&pool),"create frame-owned old main pool");}
    auto& list=world.old_main_commands[slot_index][k];
    while(list.size()<=use){VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_SECONDARY;allocation.commandBufferCount=1;list.emplace_back();check(vkAllocateCommandBuffers(device,&allocation,&list.back()),"allocate old main secondary");}
    return list[use];
}
void begin_old_main_secondary(VkCommandBuffer target,const VkFormat* formats,uint32_t color_count,VkFormat depth,VkExtent2D area){
    VkCommandBufferInheritanceRenderingInfo rendering{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_RENDERING_INFO};rendering.colorAttachmentCount=color_count;rendering.pColorAttachmentFormats=formats;
    rendering.depthAttachmentFormat=depth;rendering.rasterizationSamples=VK_SAMPLE_COUNT_1_BIT;
    VkCommandBufferInheritanceInfo inheritance{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,&rendering};
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT|VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT;begin.pInheritanceInfo=&inheritance;
    check(vkBeginCommandBuffer(target,&begin),"begin old main secondary");world_viewport(target,area.width,area.height);
}
// Same attachments, loaded: one instance for the secondaries, then inline again for the rest of the pass.
void execute_old_main(VkCommandBuffer cmd,const VkRenderingInfo* resume,uint32_t workers,const VkCommandBuffer* secondaries){
    std::vector<VkRenderingAttachmentInfo> colors(resume->pColorAttachments,resume->pColorAttachments+resume->colorAttachmentCount);for(auto& c:colors)if(c.imageView)c.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;
    VkRenderingAttachmentInfo depth{};if(resume->pDepthAttachment){depth=*resume->pDepthAttachment;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;}
    VkRenderingInfo loaded=*resume;loaded.pColorAttachments=colors.data();loaded.pDepthAttachment=resume->pDepthAttachment?&depth:nullptr;
    vkCmdEndRendering(cmd);loaded.flags=VK_RENDERING_CONTENTS_SECONDARY_COMMAND_BUFFERS_BIT;vkCmdBeginRendering(cmd,&loaded);
    vkCmdExecuteCommands(cmd,workers,secondaries);vkCmdEndRendering(cmd);
    loaded.flags=0;vkCmdBeginRendering(cmd,&loaded);world_viewport(cmd,resume->renderArea.extent.width,resume->renderArea.extent.height);
    world.old_main_tasks+=workers;++world.old_main_frames;
}
// Whether this frame's G-buffer pass may add the velocity target (gbuffer_velocity_begin's own test, without its
// writes). Such frames record OLD main at the G-buffer, where the attachment set is known.
bool gbuffer_velocity_possible(){
    for(const auto& pipeline:world.pipelines)if(pipeline.velocity)return true;
    if(opaque_stock.ready&&opaque_reference.frame_ready){for(const auto& pipeline:opaque_stock.newer)if(pipeline.velocity)return true;for(const auto& pipeline:opaque_stock.older)if(pipeline.velocity)return true;}
    if(pass_ready_now())for(const auto& group:pass_groups())if(group.key.view==0&&group.kind==native_pass::Kind::Colour&&group.count()&&pass_scene.pipelines.at(group.key.shader<4?group.key.shader:12+group.key.shader-4).velocity)return true;
    return false;
}
// A frame that failed after the kick never joined it: settle those recordings first.
void settle_old_main_ahead(){for(auto& ahead:old_main_ahead)if(ahead.active){ahead.active=false;try{ahead.jobs.wait();}catch(...){}}}
// Once a frame after prepare, before the shadow passes: resets this slot's OLD main pools, then starts each large OLD
// phase on workers, so its draws (the planet's voxel cells) record while this thread records the spot shadows and
// cascades, as DX11's deferred contexts overlap passes. Everything it reads (draws, selection, indirect plan, stock
// reference) is final by now. SE_VULKAN_OLD_MAIN_AHEAD=0 records at the G-buffer instead.
void start_old_main_ahead(WorldSlot& slot){
    settle_old_main_ahead();main_selection_ahead=false;world.old_main_uses=0;
    for(uint32_t k=0;k<4;++k)if(world.old_main_pools[slot_index][k])check(vkResetCommandPool(device,world.old_main_pools[slot_index][k],0),"reset completed old main pool");
    static const bool enabled=env_flag("SE_VULKAN_OLD_MAIN_AHEAD",true);
    if(!enabled||!parallel_main||gpu_pass.pool||!extent.width||!extent.height||gbuffer_velocity_possible())return;
    // The selection the G-buffer would build; start_new_main_entries and the G-buffer keep it.
    if(!world.indirect_stats.enabled){auto& selection=world.current().main_selection;selection.clear();for(uint32_t i:world.current().order)if(!(world.current().draws[i].packet.flags&(4096|8192)))selection.push_back(i);}
    main_selection_ahead=true;VkDescriptorSet stock_set=VK_NULL_HANDLE;uint32_t started=0;
    cpu_lap("old main ahead entries");old_main_entries_all({&old_main_ahead[0].entries,&old_main_ahead[1].entries,&old_main_ahead[2].entries,&old_main_ahead[3].entries});cpu_lap("old main ahead submit");
    for(uint32_t phase=0;phase<4;++phase){auto& ahead=old_main_ahead[phase];ahead.workers=old_main_worker_count(ahead.entries,true);if(ahead.workers<2)continue;
        bool stock=std::any_of(ahead.entries.begin(),ahead.entries.end(),[](const OldMainEntry& e){return e.kind!=0;});if(stock&&!stock_set)stock_set=opaque_stock_view_set(slot,false);
        uint32_t use=world.old_main_uses++;for(uint32_t k=0;k<ahead.workers;++k)ahead.secondaries[k]=old_main_secondary(k,use);
        ahead.counts={};ahead.color_count=3;ahead.active=true;started+=ahead.workers;
        // Normal priority, after the cascade tasks: the cascades are joined first.
        for(uint32_t k=0;k<ahead.workers;++k)sevk_jobs::shared().submit(ahead.jobs,sevk_jobs::Spot,sevk_jobs::Priority::Normal,[this,&ahead,&slot,k,phase,set=stock?stock_set:VK_NULL_HANDLE]{
            critical_profile::Bind lane(critical.record_worker(12+k));tl_suppress_marks=true;struct Restore{~Restore(){tl_suppress_marks=false;}} restore;
            const VkFormat formats[3]{stock_formats[0],stock_formats[1],stock_formats[2]};VkCommandBuffer target=ahead.secondaries[k];
            begin_old_main_secondary(target,formats,3,VK_FORMAT_D32_SFLOAT,extent);
            uint32_t first=uint32_t(uint64_t(ahead.entries.size())*k/ahead.workers),last=uint32_t(uint64_t(ahead.entries.size())*(k+1)/ahead.workers);
            ahead.counts[k]=record_old_range(target,slot,phase,ahead.entries,first,last,set);check(vkEndCommandBuffer(target),"end old main secondary");});
    }
    record_count("old main ahead workers",double(started));
}
void record_old_main(VkCommandBuffer cmd,WorldSlot& slot,uint32_t phase,const VkRenderingInfo* resume=nullptr){
    // Resident voxel buckets lead their stock phase (OLD, non-decal), inline before its recorded secondaries.
    if(phase==0&&voxel_resident_frame)performance.main_commands+=record_voxel_resident(cmd,slot,resume?resume->colorAttachmentCount:3u);
    auto& ahead=old_main_ahead[phase];
    if(ahead.active){ahead.active=false;if(old_main_voxels(ahead.entries))frame_mark("gbuffer voxels");cpu_lap("old main ahead wait");ahead.jobs.wait();
        if(resume&&resume->colorAttachmentCount==ahead.color_count&&resume->pDepthAttachment&&resume->pDepthAttachment->imageView){
            execute_old_main(cmd,resume,ahead.workers,ahead.secondaries.data());for(uint32_t k=0;k<ahead.workers;++k)add_old_counts(ahead.counts[k]);return;}
        // The pass differs from the one recorded for (not expected: velocity frames never record ahead): record inline.
        add_old_counts(record_old_range(cmd,slot,phase,ahead.entries,0,uint32_t(ahead.entries.size())));return;}
    std::vector<OldMainEntry> entries;old_main_entries(phase,entries);
    uint32_t workers=resume?old_main_worker_count(entries,false):0u;
    if(entries.size()>=384){record_count("old main workers",double(workers));}
    if(workers<2){add_old_counts(record_old_range(cmd,slot,phase,entries,0,uint32_t(entries.size())));return;}
    if(old_main_voxels(entries))frame_mark("gbuffer voxels");
    uint32_t use=world.old_main_uses++;bool stock=std::any_of(entries.begin(),entries.end(),[](const OldMainEntry& e){return e.kind!=0;});
    const VkDescriptorSet stock_set=stock?opaque_stock_view_set(slot,false):VK_NULL_HANDLE;
    std::array<VkCommandBuffer,4> secondaries{};std::array<OldMainCounts,4> counts{};
    for(uint32_t k=0;k<workers;++k)secondaries[k]=old_main_secondary(k,use);
    std::vector<VkFormat> formats(resume->colorAttachmentCount,VK_FORMAT_UNDEFINED);
    for(uint32_t c=0;c<resume->colorAttachmentCount;++c){if(!resume->pColorAttachments[c].imageView)continue;
        formats[c]=c<3?stock_formats[c]:c==3?VK_FORMAT_R16G16_SFLOAT:attach_vk_format(world.attach[c-4].format);}
    VkFormat depth=resume->pDepthAttachment&&resume->pDepthAttachment->imageView?VK_FORMAT_D32_SFLOAT:VK_FORMAT_UNDEFINED;
    auto record=[&](uint32_t k){critical_profile::Bind lane(critical.record_worker(12+k));tl_suppress_marks=true;struct Restore{~Restore(){tl_suppress_marks=false;}} restore;
        VkCommandBuffer target=secondaries[k];begin_old_main_secondary(target,formats.data(),resume->colorAttachmentCount,depth,resume->renderArea.extent);
        uint32_t first=uint32_t(uint64_t(entries.size())*k/workers),last=uint32_t(uint64_t(entries.size())*(k+1)/workers);
        counts[k]=record_old_range(target,slot,phase,entries,first,last,stock_set);check(vkEndCommandBuffer(target),"end old main secondary");};
    sevk_jobs::Group jobs;for(uint32_t k=1;k<workers;++k)sevk_jobs::shared().submit(jobs,sevk_jobs::Spot,sevk_jobs::Priority::High,[&record,k]{record(k);});
    std::exception_ptr failure;try{record(0);}catch(...){failure=std::current_exception();}
    cpu_lap("old main wait");try{jobs.wait();}catch(...){if(!failure)failure=std::current_exception();}
    if(failure)std::rethrow_exception(failure);
    execute_old_main(cmd,resume,workers,secondaries.data());
    for(auto& c:counts)add_old_counts(c);
}
// NEW main entries: managed draws, GPU-opaque stock batches and native pass groups in stock owner order. Reads only
// prepared frame state (selection, indirect plan, the recording's pass snapshot, owner orders), so frames without
// stock entries build it on a worker from the end of prepare (SE_VULKAN_EARLY_MAIN_ENTRIES=0 builds it inline, C1).
using NewMainEntry=gpu_opaque::MainEntry;
std::vector<NewMainEntry> new_main_entries;sevk_jobs::Group new_main_job;bool new_main_pending{};
bool early_main_entries=env_flag("SE_VULKAN_EARLY_MAIN_ENTRIES",true);
void build_new_main_entries(std::vector<NewMainEntry>& output,bool with_stock){
    auto& r=opaque_reference;
    static const bool order_cache_enabled=env_flag("SE_VULKAN_GPU_OPAQUE_MAIN_ORDER_CACHE",true);
    uint32_t view=with_stock&&gpu_resident.published?gpu_resident.view_map[0]:0;
    bool stock_visible=with_stock&&opaque_stock.ready&&r.frame_ready&&view<r.view_count&&(r.views[view].flags&1);
    bool cached=stock_visible&&order_cache_enabled&&gpu_resident.published&&r.view_batches;
    auto& entries=cached?r.stock_main_order.dynamic:output;
    entries.clear();const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    const auto& owners=world.current().main_owner_orders;
    auto managed=[&](uint32_t draw,uint32_t index){const auto& d=world.current().draws[draw];if(world_main_phase(d.packet.pipeline,d.packet.flags)==4)entries.push_back({d.main_order?d.main_order:draw+1,d.main_part,0,index});};
    if(plan){for(uint32_t i=0;i<plan->runs.size();++i)managed(selection[plan->runs[i].selection_start],i);}else for(uint32_t i=0;i<selection.size();++i)managed(selection[i],i);
    auto owner_order=[&](uint32_t owner){auto found=owners.find(owner);if(found!=owners.end())return found->second;auto resident=world.resident_main_owners.find(owner);return resident==world.resident_main_owners.end()?UINT32_MAX:resident->second;};
    if(cached){
        auto batch_info=[&](uint32_t b){
            struct Info {bool old;uint32_t group,part;};
            if(opaque_stock.batches.at(b).input.old)return Info{true,0,0};
            const auto& key=gpu_resident.upload.source.batches.at(b);return Info{false,key.group,key.part};
        };
        bool hit=r.stock_main_order.update(r.rec_actors,r.rec_versions,uint32_t(r.family_inputs.size()),
            world.resident_main_owners,world.resident_main_order_revision,owners,r.recording_batches.at(view),batch_info);
        record_count("new main stock order reused",hit?1.0:0.0);
        cpu_lap("new main stock entries");
    }else if(with_stock&&opaque_stock.ready&&r.frame_ready){
        if(stock_visible){
            // The recording's actor rows (Build writes the live ones alongside it), in four chunks: owner lookups are reads.
            const auto& actors=r.rec_actors;const uint32_t n=uint32_t(actors.size());std::array<std::vector<uint32_t>,4> orders;
            auto chunk=[&](uint32_t k){auto& order=orders[k];order.assign(r.family_inputs.size(),UINT32_MAX);for(uint32_t i=uint32_t(uint64_t(n)*k/4);i<uint32_t(uint64_t(n)*(k+1)/4);++i){const auto& actor=actors[i];if(!(actor.flags&2))order.at(actor.family)=std::min(order.at(actor.family),owner_order(actor.owner));}};
            if(parallel_prepare&&n>=1024)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,4,chunk);else for(uint32_t k=0;k<4;k++)chunk(k);
            auto& family_order=orders[0];for(uint32_t k=1;k<4;k++)for(size_t f=0;f<family_order.size();f++)family_order[f]=std::min(family_order[f],orders[k][f]);cpu_lap("new main family order");
            uint32_t count=r.view_batches?uint32_t(r.recording_batches.at(view).size()):uint32_t(opaque_stock.batches.size());
            for(uint32_t n=0;n<count;++n){uint32_t b=r.view_batches?r.recording_batches[view][n]:n;if(opaque_stock.batches[b].input.old)continue;uint32_t order=UINT32_MAX,part=0;
                if(gpu_resident.published){const auto& key=gpu_resident.upload.source.batches.at(b);if(!key.group)throw std::runtime_error("NEW batch lost its family order identity");order=family_order.at(key.group-1);part=key.part;}
                else{part=UINT32_MAX;for(uint32_t p=0;p<r.part_inputs.size();++p)if(r.part_inputs[p].reserved==b&&(r.part_inputs[p].flags&2)){order=std::min(order,family_order.at(r.part_inputs[p].family));part=std::min(part,p);}}
                // Unmapped/raw producers still draw in their original order.
                entries.push_back({order==UINT32_MAX?UINT32_MAX-2:order,order==UINT32_MAX?b:part,1,b});}
        }
        cpu_lap("new main stock entries");
    }
    // A stream's owner order is shared by every group drawing it: look its owners up once per stream.
    if(pass_ready_now()){const auto& groups=pass_groups();const native_pass::InstanceStream* cached_stream=nullptr;uint32_t cached_order=UINT32_MAX;
        for(uint32_t i=0;i<groups.size();++i){const auto& group=groups[i];if(group.key.view!=0||group.kind!=native_pass::Kind::Colour)continue;
            if(group.stream.get()!=cached_stream){cached_stream=group.stream.get();cached_order=UINT32_MAX;for(uint32_t owner:group.stream->owners)cached_order=std::min(cached_order,owner_order(owner));}
            uint32_t order=cached_order;entries.push_back({order==UINT32_MAX?UINT32_MAX-1:order,order==UINT32_MAX?i:group.main_part,2,i});}}
    if(with_stock)cpu_lap("new main sort");
    if(cached)r.stock_main_order.merge(output);
    else std::stable_sort(entries.begin(),entries.end(),[](const NewMainEntry& a,const NewMainEntry& b){return std::tie(a.order,a.part)<std::tie(b.order,b.part);});
    if(with_stock)cpu_lap("new main run plan");
}
// Plan 4 run merge (SE_VULKAN_GPU_OPAQUE_RUNS=0 turns it off). Consecutive NEW stock entries of the main list that share
// pipeline, buffers and cull mode draw as one indirect run. The CPU prepares the list/table before culling; stage 10
// copies each run's draws, in list order, into the run region before the G-buffer, so the draws and their order are those
// of one indirect draw per batch. An entry that records nothing (other phase, no capacity) does not break a run.
// A merged run: draws from the run region (base), counted at count_index, up to capacity.
struct StockRunDraw {uint32_t base,count_index,capacity;};
bool gpu_opaque_runs=env_flag("SE_VULKAN_GPU_OPAQUE_RUNS",true);bool stock_runs_ready{};
std::vector<NewMainEntry> stock_run_entries;std::vector<uint32_t> stock_run_of,stock_run_first;std::vector<StockRunDraw> stock_run_draws;
std::vector<uint64_t> stock_run_keys;std::vector<uint32_t> stock_run_table;
bool stock_run_entry(uint32_t b){const auto& in=opaque_stock.batches[b].input;return !in.old&&main_geometry_phase(false,in.main_pipeline>=12,0u)==4&&opaque_reference.ranges[b].capacity!=0;}
void prepare_stock_runs(){
    stock_runs_ready=false;auto& r=opaque_reference;auto& s=opaque_stock;
    if(!gpu_opaque_runs||!s.ready||!r.frame_ready||!world_new_main_ordered()||new_main_pending)return;
    auto& slot=r.slots[slot_index];if(!r.run_region||!slot.runs.handle||!slot.runs.mapped)return;
    uint32_t view=gpu_resident.published?gpu_resident.view_map[0]:0;if(view>=r.view_count||!(r.views[view].flags&1)||(r.views[view].flags&2))return;
    // The selection record_new_main would use (the G-buffer fills it the same way when there is no indirect plan).
    if(!world.indirect_stats.enabled){auto& selection=world.current().main_selection;selection.clear();for(uint32_t i:world.current().order)if(!(world.current().draws[i].packet.flags&(4096|8192)))selection.push_back(i);}
    build_new_main_entries(stock_run_entries,true);
    // The plan depends on stock batch identities and where other owners interrupt
    // their runs. Other owners' per-frame packet indices do not affect the plan;
    // record_new_main still reads those owners from this frame's entry list.
    static const bool cache_enabled=env_flag("SE_VULKAN_GPU_OPAQUE_RUN_CACHE",true);
    auto key=[](const NewMainEntry& e){return (uint64_t(e.kind)<<32)|(e.kind==1?e.index:0u);};
    bool reuse=cache_enabled&&r.run_plan_valid&&r.run_plan_view==view&&r.run_plan_view_count==r.view_count&&stock_run_keys.size()==stock_run_entries.size();
    if(reuse)for(size_t i=0;i<stock_run_entries.size();++i)if(stock_run_keys[i]!=key(stock_run_entries[i])){reuse=false;break;}
    record_count("new main run plan reused",reuse?1.0:0.0);
    if(!reuse){r.run_plan_valid=false;
    stock_run_of.assign(stock_run_entries.size(),UINT32_MAX);stock_run_first.clear();stock_run_draws.clear();
    const uint32_t region=r.view_count*r.draw_capacity,count_base=r.view_count*r.batch_count+1+r.view_count;
    std::vector<uint32_t> runs,items;uint32_t output=0;const OpaqueStockState::Batch* last=nullptr;
    for(uint32_t i=0;i<stock_run_entries.size();++i){const auto& e=stock_run_entries[i];if(e.kind!=1){last=nullptr;continue;}
        if(!stock_run_entry(e.index))continue;
        const auto& b=s.batches[e.index];const auto range=r.ranges[e.index];
        if(!last||last->input.main_pipeline!=b.input.main_pipeline||((last->input.flags^b.input.flags)&1)||last->vertices!=b.vertices||last->indices!=b.indices){
            stock_run_first.push_back(i);stock_run_draws.push_back({region+output,count_base+uint32_t(stock_run_draws.size()),0});runs.insert(runs.end(),{uint32_t(items.size()/3),0u,region+output});}
        stock_run_draws.back().capacity+=range.capacity;runs[runs.size()-2]++;stock_run_of[i]=uint32_t(stock_run_draws.size()-1);
        items.insert(items.end(),{view*r.draw_capacity+range.first,e.index*r.view_count+view,range.capacity});output+=range.capacity;last=&b;}
    const uint32_t n=uint32_t(stock_run_draws.size());if(!n||output>r.draw_capacity)return;
    stock_run_table.assign({n,count_base});stock_run_table.insert(stock_run_table.end(),runs.begin(),runs.end());stock_run_table.insert(stock_run_table.end(),items.begin(),items.end());
    if(stock_run_table.size()*4>slot.runs.bytes)return;
    stock_run_keys.clear();stock_run_keys.reserve(stock_run_entries.size());for(const auto& e:stock_run_entries)stock_run_keys.push_back(key(e));
    r.run_plan_view=view;r.run_plan_view_count=r.view_count;++r.run_plan_revision;r.run_plan_valid=true;
    }
    const uint32_t n=uint32_t(stock_run_draws.size());
    // begin_frame waited this slot: its run table is free.
    // Each slot retains its own table until a different CPU plan is published.
    if(slot.run_plan_revision!=r.run_plan_revision){std::memcpy(slot.runs.mapped,stock_run_table.data(),stock_run_table.size()*4);check(vmaFlushAllocation(allocator,slot.runs.memory,0,stock_run_table.size()*4),"flush stock run table");slot.run_plan_revision=r.run_plan_revision;}
    record_count("new main merged runs",double(n));
    if(gpu_owners.enabled)record_count("new main tracked merged runs",double(n));
    stock_runs_ready=true;
}
// Starts the entry build on a worker at the end of prepare; record_new_main joins it.
void start_new_main_entries(){
    // A frame that failed after the kick never joined it: settle that build first.
    if(new_main_pending){try{new_main_job.wait();}catch(...){}new_main_pending=false;}
    if(!early_main_entries||!world_new_main_ordered()||opaque_stock.ready)return;
    if(!world.indirect_stats.enabled&&!main_selection_ahead){auto& selection=world.current().main_selection;selection.clear();for(uint32_t i:world.current().order)if(!(world.current().draws[i].packet.flags&(4096|8192)))selection.push_back(i);}
    new_main_pending=true;sevk_jobs::shared().submit(new_main_job,sevk_jobs::Spot,sevk_jobs::Priority::High,[this]{build_new_main_entries(new_main_entries,false);});
}
void record_new_main(VkCommandBuffer cmd,WorldSlot& slot,const VkRenderingInfo* resume=nullptr){
    const auto& selection=world.current().main_selection;const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr;
    using Entry=NewMainEntry;std::vector<Entry> entries;
    bool runs=stock_runs_ready;stock_runs_ready=false;
    if(runs)entries.swap(stock_run_entries);else if(new_main_pending){new_main_job.wait();new_main_pending=false;entries.swap(new_main_entries);}else build_new_main_entries(entries,true);
    // Records entries [begin,end) into target; runs of consecutive managed draws stay one selection call. Splitting
    // a run at a range boundary records the same draws in the same order.
    struct Counts{uint64_t commands{},groups{},packets{};};
    auto record_range=[&](VkCommandBuffer target,uint32_t begin,uint32_t end_entry,VkDescriptorSet* indexed_set,Counts& counts){
        StockBinding bound;
        for(uint32_t i=begin;i<end_entry;){const auto& entry=entries[i];if(entry.kind==0){bound={};uint32_t end=i+1;while(end<end_entry&&entries[end].kind==0&&entries[end].index==entries[end-1].index+1)++end;
                auto count=plan?record_world_selection(target,slot,selection,-1,plan,world.current().indirect_bases[0],false,4,entry.index,entries[end-1].index+1):record_world_selection(target,slot,std::span(selection).subspan(entry.index,end-i),-1,nullptr,0,false,4);
                counts.commands+=count.commands;counts.groups+=count.groups;counts.packets+=count.packets;i=end;
            }else if(runs&&entry.kind==1){uint32_t run=stock_run_of[i];if(run!=UINT32_MAX&&stock_run_first[run]==i)counts.commands+=record_opaque_stock_view(target,slot,0,false,nullptr,nullptr,0,nullptr,4,entry.index,indexed_set,&bound,&stock_run_draws[run]);++i;
            }else{if(entry.kind!=1)bound={};counts.commands+=entry.kind==1?record_opaque_stock_view(target,slot,0,false,nullptr,nullptr,0,nullptr,4,entry.index,indexed_set,&bound):record_pass_view(target,slot,0,false,nullptr,nullptr,0,nullptr,4,entry.index,false);++i;}
        }
    };
    // Contiguous entry ranges record into slot-owned secondaries and execute in
    // the original order. Stock workers share one owner-prepared read-only set;
    // their bind caches and descriptor-set variables remain worker-local.
    cpu_lap("new main record");record_count("new main entries",double(entries.size()));
    // Merge payoff: runs of consecutive stock entries sharing pipeline and buffers (one indirect draw each if merged).
    if(record_laps.enabled&&opaque_stock.ready){uint32_t stock=0,pass=0,runs=0;const OpaqueStockState::Batch* last=nullptr;
        for(auto& e:entries){if(e.kind!=1){last=nullptr;if(e.kind==2)++pass;continue;}++stock;const auto& b=opaque_stock.batches[e.index];
            if(!last||last->input.old!=b.input.old||last->input.main_pipeline!=b.input.main_pipeline||last->vertices!=b.vertices||last->indices!=b.indices||((last->input.flags^b.input.flags)&1))++runs;last=&b;}
        record_count("new main stock entries",double(stock));record_count("new main pass entries",double(pass));record_count("new main stock runs",double(runs));}bool stock_entries=std::any_of(entries.begin(),entries.end(),[](const Entry& e){return e.kind==1;});
    static const bool stock_parallel=env_flag("SE_VULKAN_GPU_OPAQUE_PARALLEL_MAIN",true);
    uint32_t workers=parallel_main&&resume&&(!stock_entries||stock_parallel)&&entries.size()>=384?std::min<uint32_t>(4,std::min<uint32_t>(uint32_t(entries.size()/192),sevk_jobs::shared().worker_count()+1)):0u;
    record_count("new main workers",double(workers));
    world.main_tasks=0;
    if(workers<2){Counts counts;VkDescriptorSet indexed_set{};record_range(cmd,0,uint32_t(entries.size()),&indexed_set,counts);
        performance.main_commands+=uint32_t(counts.commands);world.indirect_stats.main_groups+=uint32_t(counts.groups);world.indirect_stats.grouped_draws+=uint32_t(counts.packets);return;}
    const VkDescriptorSet stock_set=stock_entries?opaque_stock_view_set(slot,false):VK_NULL_HANDLE;
    std::array<VkCommandBuffer,4> secondaries{};std::array<Counts,4> counts{};
    for(uint32_t k=0;k<workers;++k){auto& pool=world.main_pools[slot_index][k];
        if(!pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=queue_family;check(vkCreateCommandPool(device,&info,nullptr,&pool),"create frame-owned main pool");}
        // This slot's previous frame has completed, as for the spot pools.
        check(vkResetCommandPool(device,pool,0),"reset completed main pool");auto& list=world.main_commands[slot_index][k];
        if(list.empty()){VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_SECONDARY;allocation.commandBufferCount=1;list.emplace_back();check(vkAllocateCommandBuffers(device,&allocation,&list.back()),"allocate main secondary");}
        secondaries[k]=list[0];}
    // Inherited formats: the three stock GBuffer targets, the motion target, then declared pack attachments.
    std::vector<VkFormat> formats(resume->colorAttachmentCount,VK_FORMAT_UNDEFINED);
    for(uint32_t c=0;c<resume->colorAttachmentCount;++c){if(!resume->pColorAttachments[c].imageView)continue;
        formats[c]=c<3?stock_formats[c]:c==3?VK_FORMAT_R16G16_SFLOAT:attach_vk_format(world.attach[c-4].format);}
    auto record=[&](uint32_t k){critical_profile::Bind lane(critical.record_worker(12+k));tl_suppress_marks=true;struct Restore{~Restore(){tl_suppress_marks=false;}} restore;
        VkCommandBuffer target=secondaries[k];
        VkCommandBufferInheritanceRenderingInfo rendering{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_RENDERING_INFO};rendering.colorAttachmentCount=resume->colorAttachmentCount;rendering.pColorAttachmentFormats=formats.data();
        rendering.depthAttachmentFormat=resume->pDepthAttachment&&resume->pDepthAttachment->imageView?VK_FORMAT_D32_SFLOAT:VK_FORMAT_UNDEFINED;rendering.rasterizationSamples=VK_SAMPLE_COUNT_1_BIT;
        VkCommandBufferInheritanceInfo inheritance{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,&rendering};
        VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT|VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT;begin.pInheritanceInfo=&inheritance;
        check(vkBeginCommandBuffer(target,&begin),"begin main secondary");world_viewport(target,resume->renderArea.extent.width,resume->renderArea.extent.height);
        uint32_t first=uint32_t(uint64_t(entries.size())*k/workers),last=uint32_t(uint64_t(entries.size())*(k+1)/workers);
        // A merged run is emitted only at its global first entry. If it crosses
        // a partition boundary, the left secondary emits the whole run and the
        // right skips its continuation; no fallback can interrupt that run.
        VkDescriptorSet indexed_set=stock_set;
        record_range(target,first,last,&indexed_set,counts[k]);check(vkEndCommandBuffer(target),"end main secondary");};
    sevk_jobs::Group jobs;for(uint32_t k=1;k<workers;++k)sevk_jobs::shared().submit(jobs,sevk_jobs::Spot,sevk_jobs::Priority::High,[&record,k]{record(k);});
    std::exception_ptr failure;try{record(0);}catch(...){failure=std::current_exception();}
    cpu_lap("new main wait");try{jobs.wait();}catch(...){if(!failure)failure=std::current_exception();}
    if(failure)std::rethrow_exception(failure);
    // Same attachments, loaded: one instance for the secondaries, then inline again for the rest of the pass.
    std::vector<VkRenderingAttachmentInfo> colors(resume->pColorAttachments,resume->pColorAttachments+resume->colorAttachmentCount);for(auto& c:colors)if(c.imageView)c.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;
    VkRenderingAttachmentInfo depth{};if(resume->pDepthAttachment){depth=*resume->pDepthAttachment;depth.loadOp=VK_ATTACHMENT_LOAD_OP_LOAD;}
    VkRenderingInfo loaded=*resume;loaded.pColorAttachments=colors.data();loaded.pDepthAttachment=resume->pDepthAttachment?&depth:nullptr;
    vkCmdEndRendering(cmd);loaded.flags=VK_RENDERING_CONTENTS_SECONDARY_COMMAND_BUFFERS_BIT;vkCmdBeginRendering(cmd,&loaded);
    vkCmdExecuteCommands(cmd,workers,secondaries.data());vkCmdEndRendering(cmd);
    loaded.flags=0;vkCmdBeginRendering(cmd,&loaded);world_viewport(cmd,resume->renderArea.extent.width,resume->renderArea.extent.height);
    world.main_tasks=workers;++world.parallel_main_frames;
    for(auto& c:counts){performance.main_commands+=uint32_t(c.commands);world.indirect_stats.main_groups+=uint32_t(c.groups);world.indirect_stats.grouped_draws+=uint32_t(c.packets);}
}
void render_guest_depth_views(VkCommandBuffer cmd,WorldSlot& slot) {
    if(!guest.depth_configured)return;
    for(uint32_t view=0;view<guest.depth_count;view++) {
        auto found=guest.images.find(guest.depth_images[view]);
        if(found==guest.images.end() || found->second.format!=VK_FORMAT_D32_SFLOAT) throw std::runtime_error("guest scene-depth target retired before recording");
        auto& image=found->second;
        barrier(cmd,image.image.handle,image.layout,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,image.layout==VK_IMAGE_LAYOUT_UNDEFINED?0:VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
        VkRenderingAttachmentInfo depth{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};
        depth.imageView=image.image.view;depth.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;depth.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;depth.storeOp=VK_ATTACHMENT_STORE_OP_STORE;depth.clearValue.depthStencil={1,0};
        VkRenderingInfo info{VK_STRUCTURE_TYPE_RENDERING_INFO};info.renderArea={{0,0},{image.width,image.height}};info.layerCount=1;info.pDepthAttachment=&depth;
        vkCmdBeginRendering(cmd,&info);world_viewport(cmd,image.width,image.height);
        std::vector<uint32_t> casters;
        for(uint32_t i:world.current().order) {
            const auto& packet=world.current().draws[i].packet;
            if(!(packet.flags&512u) && (packet.reserved&(1u<<(8+view))))casters.push_back(i);
        }
        // Projection slots 73..75 follow the eight stock views and 64 spots.
        // The regular depth-material variants keep alpha/skin/instance/voxel
        // behavior; these views never borrow or replace stock cascade maps.
        record_world_selection(cmd,slot,casters,int(72+view));
        vkCmdEndRendering(cmd);
        barrier(cmd,image.image.handle,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,
            VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        image.layout=VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;guest.depth_ready|=1u<<view;
    }
    guest.depth_configured=false;
}
VkDescriptorPool cascade_descriptor_pool(uint32_t cascade){
    auto& pool=world.cascade_descriptor_pools[slot_index][cascade];
    if(pool)return pool;
    std::array<VkDescriptorPoolSize,5> sizes{{{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,16384},{VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER_DYNAMIC,8192},{VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE,65536},{VK_DESCRIPTOR_TYPE_SAMPLER,16384},{VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,256}}};
    VkDescriptorPoolCreateInfo info{VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO};info.maxSets=4096;info.poolSizeCount=uint32_t(sizes.size());info.pPoolSizes=sizes.data();
    check(vkCreateDescriptorPool(device,&info,nullptr,&pool),"create cascade descriptor pool");
    return pool;
}
// A cascade with many casters records in up to four chunks on separate workers, each into its own secondary, executed
// in order inside the cascade's rendering scope, so the GPU sees the same draw order. One cascade at 1500 m/s held
// about 1,250 voxel casters and took 445 us on one worker while the recording thread waited about 300 us for it.
// SE_VULKAN_CASCADE_CHUNKS sets the most chunks (1 records each cascade whole); SE_VULKAN_CASCADE_CHUNK_DRAWS the
// fewest draws a chunk takes.
static uint32_t cascade_env(const char* name,uint32_t fallback){const char* v=std::getenv(name);return v&&*v?uint32_t(std::strtoul(v,nullptr,10)):fallback;}
uint32_t cascade_chunk_count(uint32_t c){
    static const uint32_t most=std::clamp(cascade_env("SE_VULKAN_CASCADE_CHUNKS",4u),1u,4u),least=std::max(1u,cascade_env("SE_VULKAN_CASCADE_CHUNK_DRAWS",256u));
    const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[c+1]:nullptr;
    size_t items=plan?plan->runs.size():world.current().cascade_casters[c].size();
    return std::clamp(uint32_t(items/least),1u,most);
}
std::pair<uint32_t,uint32_t> cascade_chunk_range(uint32_t c,uint32_t k,uint32_t chunks){
    const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[c+1]:nullptr;
    uint64_t items=plan?plan->runs.size():world.current().cascade_casters[c].size();
    return {uint32_t(items*k/chunks),uint32_t(items*(k+1)/chunks)};
}
VkCommandBuffer cascade_chunk_command(uint32_t c,uint32_t k){return k?world.cascade_chunk_commands[slot_index][c][k-1]:world.cascade_commands[slot_index][c];}
void prepare_cascade_commands(){
    for(uint32_t c=0;c<shadow_count;++c){if(scheduled_shadows && !(shadow_update_mask&(1u<<c)))continue;auto& pool=world.cascade_pools[slot_index][c];auto& command=world.cascade_commands[slot_index][c];
        if(!pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=queue_family;check(vkCreateCommandPool(device,&info,nullptr,&pool),"create frame-owned cascade pool");
            VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_SECONDARY;allocation.commandBufferCount=1;check(vkAllocateCommandBuffers(device,&allocation,&command),"allocate cascade secondary");}
        check(vkResetCommandPool(device,pool,0),"reset completed cascade pool");
        auto descriptors=cascade_descriptor_pool(c);check(vkResetDescriptorPool(device,descriptors,0),"reset cascade descriptor pool");
        world.cascade_chunks[c]=cascade_chunk_count(c);
        for(uint32_t k=1;k<world.cascade_chunks[c];++k){auto& chunk_pool=world.cascade_chunk_pools[slot_index][c][k-1];auto& chunk=world.cascade_chunk_commands[slot_index][c][k-1];
            if(!chunk_pool){VkCommandPoolCreateInfo info{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};info.queueFamilyIndex=queue_family;check(vkCreateCommandPool(device,&info,nullptr,&chunk_pool),"create cascade chunk pool");
                VkCommandBufferAllocateInfo allocation{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};allocation.commandPool=chunk_pool;allocation.level=VK_COMMAND_BUFFER_LEVEL_SECONDARY;allocation.commandBufferCount=1;check(vkAllocateCommandBuffers(device,&allocation,&chunk),"allocate cascade chunk secondary");}
            check(vkResetCommandPool(device,chunk_pool,0),"reset completed cascade chunk pool");}}
}
GeometryRecordCounts record_cascade_secondary(uint32_t c,uint32_t k=0,uint32_t chunks=1){
    critical_profile::Bind critical_lane(critical.record_worker(c));
    critical_profile::Scope critical_worker(critical_profile::CascadeWorker,true);
    auto command=cascade_chunk_command(c,k);
    VkCommandBufferInheritanceRenderingInfo rendering{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_RENDERING_INFO};rendering.depthAttachmentFormat=VK_FORMAT_D32_SFLOAT;rendering.rasterizationSamples=VK_SAMPLE_COUNT_1_BIT;
    VkCommandBufferInheritanceInfo inheritance{VK_STRUCTURE_TYPE_COMMAND_BUFFER_INHERITANCE_INFO,&rendering};
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};begin.flags=VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT|VK_COMMAND_BUFFER_USAGE_RENDER_PASS_CONTINUE_BIT;begin.pInheritanceInfo=&inheritance;
    check(vkBeginCommandBuffer(command,&begin),"begin cascade secondary");world_viewport(command,shadow_resolution,shadow_resolution);
    auto descriptors=world.cascade_descriptor_pools[slot_index][c];
    const auto* plan=world.indirect_stats.enabled?&world.current().indirect_plans[c+1]:nullptr;std::span<const uint32_t> casters=world.current().cascade_casters[c];auto [first,last]=cascade_chunk_range(c,k,chunks);
    const uint32_t resident=k==0?record_voxel_shadow_resident(command,world.slots[slot_index],c):0u;
    auto counts=plan?record_world_selection(command,world.slots[slot_index],casters,int(c),plan,world.current().indirect_bases[c+1],false,-1,first,last):record_world_selection(command,world.slots[slot_index],chunks>1?casters.subspan(first,last-first):casters,int(c));
    counts.commands+=resident;
    if(k+1==chunks)counts.commands+=record_pass_view(command,world.slots[slot_index],c+1,false,nullptr,nullptr,0,descriptors);
    check(vkEndCommandBuffer(command),"end cascade secondary");return counts;
}
void render_world(){
    frame_mark("world targets");std::optional<critical_profile::Scope> critical_prepare;critical_prepare.emplace(critical_profile::WorldPrepare,true);
    auto profile_stamp=std::chrono::steady_clock::now();
    auto profile_take=[&](){auto now=std::chrono::steady_clock::now();uint32_t elapsed=(uint32_t)std::chrono::duration_cast<std::chrono::microseconds>(now-profile_stamp).count();profile_stamp=now;return elapsed;};
    prepare_shadow_targets(slots[slot_index].command);world_targets();auto& slot=world.slots[slot_index];auto cmd=slots[slot_index].command;check(vkResetDescriptorPool(device,slot.pool,0),"recycle completed world descriptors");slot.probe_materials.clear();
    std::memcpy(slot.frame.mapped,world.current().frame.data(),1280);std::memcpy(slot.projections.mapped,world.current().projection.data(),64);
    // Raster sees the jittered main view; host_frame/host_projection keep the unjittered copies for motion and velocity.
    jitter_frame(static_cast<uint8_t*>(slot.frame.mapped));jitter_matrix(static_cast<float*>(slot.projections.mapped));
    slot.host_frame.assign(world.current().frame.data(),world.current().frame.data()+1280);std::memcpy(slot.host_projection.data(),world.current().projection.data(),64);slot.host_projection_valid=true;for(uint32_t i=0;i<8;++i)std::memcpy(static_cast<uint8_t*>(slot.projections.mapped)+world_align(64)*(i+1),shadow_matrices[i],64);
    for(auto& config:spots.config)std::memcpy(static_cast<uint8_t*>(slot.projections.mapped)+world_align(64)*(9+config.light),config.projection,64);
    if(guest.depth_configured)for(uint32_t i=0;i<guest.depth_count;i++)
        std::memcpy(static_cast<uint8_t*>(slot.projections.mapped)+world_align(64)*(73+i),guest.depth_matrices[i],64);
    if(far_sun.configured)std::memcpy(static_cast<uint8_t*>(slot.projections.mapped)+world_align(64)*kFarSunProjection,far_sun.matrix,64);
    cpu_lap("prepare geometry");auto& object_offsets=world.current().object_offsets;auto& instance_offsets=world.current().instance_offsets;object_offsets.clear();instance_offsets.clear();uint64_t object_bytes=world.retained_objects?world.object_records.data.size():world.current().draw_objects.size(),instance_bytes=world.current().instances.data.size();
    // SE_VULKAN_PARALLEL_PREPARE (default on, C1): the per-draw prepare loops write only their own draw's slots, so
    // large frames split them in four. Recipe validation writes the shared recipe: draws whose recipe is not yet
    // valid are listed and validated serially afterwards, in order.
    {auto& draws=world.current().draws;const uint32_t n=uint32_t(draws.size());object_offsets.resize(n);instance_offsets.resize(n);
        auto geometry_range=[&](uint32_t begin,uint32_t end,std::vector<uint32_t>& invalid){for(uint32_t i=begin;i<end;++i){auto& draw=draws[i];draw.gpu_object_at=draw.object_at;
            if(draw.recipe){if(!draw.recipe->alive || draw.recipe->generation!=draw.recipe_generation)throw std::runtime_error("retired queued recipe");if(draw.recipe->valid)draw.geometry=draw.recipe->geometry;else invalid.push_back(i);}
            else draw.geometry=&world.meshes.at(draw.packet.mesh);object_offsets[i]=draw.gpu_object_at;instance_offsets[i]=draw.instance_at;}};
        std::array<std::vector<uint32_t>,4> invalid;
        if(parallel_prepare&&n>=1024)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,4,[&](uint32_t k){geometry_range(uint32_t(uint64_t(n)*k/4),uint32_t(uint64_t(n)*(k+1)/4),invalid[k]);});
        else geometry_range(0,n,invalid[0]);
        if(!(invalid[0].empty()&&invalid[1].empty()&&invalid[2].empty()&&invalid[3].empty())){std::lock_guard recipes(recipe_mutex);
            for(auto& list:invalid)for(uint32_t i:list){validate_world_recipe(*draws[i].recipe);draws[i].geometry=draws[i].recipe->geometry;}}}
    cpu_lap("prepare upload");auto perf_prepare_stamp=std::chrono::steady_clock::now();performance.geometry_us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(perf_prepare_stamp-profile_stamp).count());
    auto perf_prepare_take=[&](){auto now=std::chrono::steady_clock::now();auto us=uint32_t(std::chrono::duration_cast<std::chrono::microseconds>(now-perf_prepare_stamp).count());perf_prepare_stamp=now;return us;};
    bool material_buffers_moved=!slot.objects.handle || slot.objects.bytes<object_bytes || !slot.instances.handle || slot.instances.bytes<std::max(instance_bytes,uint64_t(64)) || !slot.frame.handle || !slot.projections.handle;
    if(material_buffers_moved||slot.material_stale)release_cached_materials(slot);
    else release_dirty_materials(slot);
    world_buffer(slot.objects,std::max(object_bytes,uint64_t(3968)),VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT|VK_BUFFER_USAGE_STORAGE_BUFFER_BIT);world_buffer(slot.instances,std::max(instance_bytes,uint64_t(64)),VK_BUFFER_USAGE_VERTEX_BUFFER_BIT);
    world.object_uploaded_bytes=0;
    if(world.retained_objects){
        if(material_buffers_moved)slot.object_versions.clear();
        slot.object_versions.resize((object_bytes+world.alignment-1)/world.alignment);slot.host_objects.resize(size_t(object_bytes));
        uint64_t first=UINT64_MAX,last=0;
        for(uint64_t id:world.object_records.selected){const auto& record=world.object_records.records.at(id);auto& version=slot.object_versions[record.offset/world.alignment];
            if(version==record.revision)continue;
            std::memcpy(static_cast<uint8_t*>(slot.objects.mapped)+record.offset,world.object_records.data.data()+record.offset,record.bytes);
            std::memcpy(slot.host_objects.data()+record.offset,world.object_records.data.data()+record.offset,record.bytes);
            version=record.revision;first=std::min(first,uint64_t(record.offset));last=std::max(last,uint64_t(record.offset)+record.bytes);world.object_uploaded_bytes+=record.bytes;}
        if(last)check(vmaFlushAllocation(allocator,slot.objects.memory,first,last-first),"flush changed retained objects");
    }else if(object_bytes)world.object_uploaded_bytes=object_bytes;
    // Object/instance bytes and their host mirrors are independent of material
    // lookup and the draw sort; copy them on a worker and join after sorting.
    // Flushes follow the join. Retained records keep their versioned copy.
    auto copy_draw_data=[&slot,object_bytes,instance_bytes,retained=world.retained_objects,&current=world.current()]{
        if(!retained){slot.host_objects.assign(current.draw_objects.data(),current.draw_objects.data()+object_bytes);if(object_bytes)std::memcpy(slot.objects.mapped,current.draw_objects.data(),size_t(object_bytes));}
        slot.host_instances.assign(current.instances.data.data(),current.instances.data.data()+instance_bytes);
        if(instance_bytes)std::memcpy(slot.instances.mapped,current.instances.data.data(),instance_bytes);};
    sevk_jobs::Group upload_job;if(world.parallel_upload)sevk_jobs::shared().submit(upload_job,sevk_jobs::Upload,sevk_jobs::Priority::Normal,copy_draw_data);else copy_draw_data();
    slot.instance_bytes_used=instance_bytes;
    struct Glue{float inverse[16],matrices[64],splits[4];uint32_t count,width,height,reserved;};static_assert(sizeof(Glue)==352);Glue glue{};std::memcpy(glue.inverse,world.current().inverse.data(),64);std::memcpy(glue.matrices,shadow_matrices,sizeof(glue.matrices));std::memcpy(glue.splits,shadow_splits,sizeof(glue.splits));glue.count=std::min(4u,shadow_count);glue.width=extent.width;glue.height=extent.height;std::memcpy(slot.glue.mapped,&glue,sizeof(glue));
    for(auto* b:{&slot.frame,&slot.projections,&slot.glue})check(vmaFlushAllocation(allocator,b->memory,0,VK_WHOLE_SIZE),"flush batched world uniforms/instances");world_light_data(slot);
    performance.upload_us=perf_prepare_take();cpu_lap("prepare materials");
    auto& materials=world.current().materials;
    {auto& draws=world.current().draws;const uint32_t n=uint32_t(draws.size());materials.resize(n);
        // Cached sets (nearly every draw of a steady frame) are looked up on four lanes, read-only; the misses then
        // run serially in draw order, as before, so allocation, the cache and its counters match the serial loop.
        // About 9,000 lookups cost the recording thread 0.5 ms a frame at a planet.
        if(parallel_prepare&&n>=1024){std::array<std::vector<uint32_t>,4> missing;std::array<uint32_t,4> recipe_hits{},cache_hits{};
            sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,4,[&](uint32_t k){
                for(uint32_t i=uint32_t(uint64_t(n)*k/4),end=uint32_t(uint64_t(n)*(k+1)/4);i<end;++i){auto& draw=draws[i];
                    if(draw.recipe){const auto& recipe=*draw.recipe;if(recipe.materials[slot_index]&&recipe.material_epochs[slot_index]==slot.material_epoch){draw.material=materials[i]=recipe.materials[slot_index];++recipe_hits[k];continue;}}
                    else{auto cached=slot.material_cache.find(world_set_key(draw,0u));if(cached!=slot.material_cache.end()){draw.material=materials[i]=cached->second;++cache_hits[k];continue;}}
                    missing[k].push_back(i);}});
            for(uint32_t k=0;k<4;++k){performance.material_hits+=recipe_hits[k]+cache_hits[k];world.current().recipe_stats.materials_reused+=recipe_hits[k];}
            for(auto& list:missing)for(uint32_t i:list){auto& draw=draws[i];draw.material=materials[i]=draw.recipe?world_recipe_material(slot,draw):world_material(slot,draw);}}
        else for(uint32_t i=0;i<n;++i){auto& draw=draws[i];draw.material=materials[i]=draw.recipe?world_recipe_material(slot,draw):world_material(slot,draw);}}
    cpu_lap("prepare pass gpu");prepare_pass_gpu(slot);
    performance.descriptors_us=perf_prepare_take();cpu_lap("prepare sort");auto sort_stamp=std::chrono::steady_clock::now();auto sort_take=[&sort_stamp]{auto now=std::chrono::steady_clock::now();double us=std::chrono::duration<double,std::micro>(now-sort_stamp).count();sort_stamp=now;return us;};
    auto& order=world.current().order;order.resize(world.current().draws.size());for(uint32_t n=0;n<order.size();++n)order[n]=n;
    // Compact per-draw copies of every comparator input. The comparator is the
    // same function of them, so std::sort yields the same order without
    // touching the large WorldDraw records on each comparison.
    struct SortKey{uint64_t old_key,mesh;VkDescriptorSet material;uint32_t phase,main_order,main_part,pipeline,technique,old_valid,owner;bool mesh_decal,old_flag,voxel;bool operator==(const SortKey&)const=default;};
    static thread_local std::vector<SortKey> keys;keys.resize(order.size());
    // Workers see neither this thread's thread_local keys nor its world.current(): take plain references here.
    // Voxel submission order (SE_VULKAN_VOXEL_FRONT_TO_BACK=0 sorts them by mesh): every voxel cell has its own
    // mesh, so the mesh sort saved no binds and scattered a planet's cells in handle order; the managed side submits
    // them near to far, which lets early depth reject the far surface.
    static const bool voxel_submission=env_flag("SE_VULKAN_VOXEL_FRONT_TO_BACK",true);
    auto& key_store=keys;const auto& key_draws=world.current().draws;
    auto key_range=[&](uint32_t begin,uint32_t end){for(uint32_t n=begin;n<end;++n){const auto& d=key_draws[n];const auto& p=d.packet;key_store[n]={d.old_order.key,p.mesh,materials[n],world_main_phase(p.pipeline,p.flags),d.main_order?d.main_order:n+1,d.main_part,p.pipeline,world_decal_technique_order(p.pipeline),d.old_order.valid,d.owner,world_mesh_decal(p.pipeline),(p.flags&0x04000000u)!=0,voxel_submission&&world_voxel(p.pipeline)};}};
    {const uint32_t n=uint32_t(order.size());if(parallel_prepare&&n>=1024)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,4,[&](uint32_t k){key_range(uint32_t(uint64_t(n)*k/4),uint32_t(uint64_t(n)*(k+1)/4));});else key_range(0,n);}
    // Sort reuse (SE_VULKAN_SORT_REUSE=0 sorts every frame): identical keys give an identical order, so when every
    // key equals this slot's previous frame (materials are per slot), its order is reused.
    static thread_local std::array<std::vector<SortKey>,2> previous_keys;static thread_local std::array<std::vector<uint32_t>,2> previous_order;
    static const bool sort_reuse=env_flag("SE_VULKAN_SORT_REUSE",true);
    double keys_us=sort_take();bool reused=sort_reuse&&previous_keys[slot_index]==keys&&previous_order[slot_index].size()==order.size();double compare_us=sort_take();
    // Reads key_store, not the thread_local keys: the parallel sort runs it on workers.
    auto draw_less=[&key_store](uint32_t a,uint32_t b){
        const auto& A=key_store[a];const auto& B=key_store[b];
        if(A.phase!=B.phase)return A.phase<B.phase;
        if(A.phase<4){if(A.old_valid!=B.old_valid)return A.old_valid<B.old_valid;
            // Equal stock keys order by owner, then submission; owner 0 keeps submission order.
            if(A.old_valid){if(A.old_key!=B.old_key)return A.old_key<B.old_key;if(A.owner!=B.owner)return A.owner<B.owner;return a<b;}}
        // NEW groups are emitted with their preprocessed parts together.
        // A global shader/mesh/decal sort breaks read-only decal ownership.
        if(A.phase==4){if(A.main_order!=B.main_order)return A.main_order<B.main_order;if(A.main_part!=B.main_part)return A.main_part<B.main_part;return a<b;}
        if(A.mesh_decal&&B.mesh_decal){
            if(A.old_flag!=B.old_flag)return A.old_flag;
            if(A.old_flag){if(A.technique!=B.technique)return A.technique<B.technique;}
            return a<b;
        }
        if(A.pipeline!=B.pipeline)return A.pipeline<B.pipeline;if(A.voxel&&B.voxel)return a<b;if(A.mesh!=B.mesh)return A.mesh<B.mesh;if(A.material!=B.material)return A.material<B.material;return a<b;
    };
    // Parallel sort (SE_VULKAN_PARALLEL_SORT=0 sorts on this thread): every branch of draw_less ends in the draw index,
    // so it is a strict total order and four sorted quarters merged give exactly std::sort's order. Flying fast the
    // keys change every frame (no reuse) and the full sort cost the recording thread about 0.2 ms.
    // Bucket sort (SE_VULKAN_BUCKET_SORT=0 uses the comparison sort below): draws whose draw_less order is decided by
    // (phase, old-key validity, pipeline) are scattered into those buckets in index order, which is already
    // draw_less's order inside voxel pipeline buckets (pipeline, then index). Only the other buckets (stock keys, NEW
    // groups, mesh decals, models by mesh and material) are sorted with draw_less itself. All mesh decals of a phase
    // share one bucket, placed by their lowest pipeline; when a non-decal pipeline of that phase falls between its
    // decal pipelines, draw_less is not bucketable and the comparison sort runs instead. At 1500 m/s about 4,150
    // draws, mostly voxel cells, took about 0.13 ms to sort on four workers. SE_VULKAN_SORT_VERIFY=1 checks the
    // result against std::sort and throws on a mismatch.
    static const bool bucket_sort=env_flag("SE_VULKAN_BUCKET_SORT",true),sort_verify=env_flag("SE_VULKAN_SORT_VERIFY",false);
    auto bucket_order=[&]()->bool{
        const uint32_t n=uint32_t(order.size());constexpr uint32_t phases=64;
        std::array<uint32_t,phases> decal_low,decal_high;decal_low.fill(UINT32_MAX);decal_high.fill(0);
        auto generic=[&](const SortKey& k){return k.phase!=4&&!(k.phase<4&&k.old_valid);};
        for(uint32_t i=0;i<n;++i){const auto& k=key_store[i];if(k.phase>=phases)return false;if(generic(k)&&k.mesh_decal){decal_low[k.phase]=std::min(decal_low[k.phase],k.pipeline);decal_high[k.phase]=std::max(decal_high[k.phase],k.pipeline);}}
        for(uint32_t i=0;i<n;++i){const auto& k=key_store[i];if(generic(k)&&!k.mesh_decal&&k.pipeline>decal_low[k.phase]&&k.pipeline<decal_high[k.phase])return false;}
        static thread_local std::vector<uint64_t> bucket_of,distinct;static thread_local std::vector<uint32_t> starts;bucket_of.resize(n);distinct.clear();
        uint64_t last=UINT64_MAX;
        for(uint32_t i=0;i<n;++i){const auto& k=key_store[i];uint64_t b;
            if(!generic(k))b=(uint64_t(k.phase)<<34)|(uint64_t(k.phase<4?1u:0u)<<33);
            else b=(uint64_t(k.phase)<<34)|(uint64_t(k.mesh_decal?decal_low[k.phase]:k.pipeline)<<1)|(k.mesh_decal||!k.voxel?1u:0u);
            bucket_of[i]=b;if(b!=last){distinct.push_back(b);last=b;}}
        std::sort(distinct.begin(),distinct.end());distinct.erase(std::unique(distinct.begin(),distinct.end()),distinct.end());
        starts.assign(distinct.size()+1,0);
        auto index_of=[&](uint64_t b){return uint32_t(std::lower_bound(distinct.begin(),distinct.end(),b)-distinct.begin());};
        last=UINT64_MAX;uint32_t at=0;
        for(uint32_t i=0;i<n;++i){if(bucket_of[i]!=last){last=bucket_of[i];at=index_of(last);}bucket_of[i]=(uint64_t(at)<<32)|i;++starts[at+1];}
        for(size_t b=0;b<distinct.size();++b)starts[b+1]+=starts[b];
        {static thread_local std::vector<uint32_t> cursor;cursor.assign(starts.begin(),starts.end()-1);for(uint32_t i=0;i<n;++i)order[cursor[uint32_t(bucket_of[i]>>32)]++]=i;}
        for(size_t b=0;b<distinct.size();++b){if(starts[b+1]-starts[b]<2)continue;bool trivial=!(distinct[b]>>33&1)&&(distinct[b]>>34)!=4&&!(distinct[b]&1);if(!trivial)std::sort(order.begin()+starts[b],order.begin()+starts[b+1],draw_less);}
        return true;
    };
    static const bool parallel_sort=env_flag("SE_VULKAN_PARALLEL_SORT",true);
    bool bucketed=false;
    if(reused){order=previous_order[slot_index];++world.sort_reuses;}
    else if(bucket_sort&&(bucketed=bucket_order())){}
    else if(parallel_sort&&parallel_prepare&&order.size()>=2048){
        const uint32_t n=uint32_t(order.size());std::array<uint32_t,5> at{};for(uint32_t k=0;k<=4;++k)at[k]=uint32_t(uint64_t(n)*k/4);
        auto first=order.begin();
        sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,4,[&](uint32_t k){std::sort(first+at[k],first+at[k+1],draw_less);});
        sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,2,2,[&](uint32_t k){std::inplace_merge(first+at[2*k],first+at[2*k+1],first+at[2*k+2],draw_less);});
        std::inplace_merge(first,first+at[2],first+n,draw_less);
    }
    else std::sort(order.begin(),order.end(),draw_less);
    if(sort_verify&&bucketed){std::vector<uint32_t> check(order.size());for(uint32_t i=0;i<check.size();++i)check[i]=i;std::sort(check.begin(),check.end(),draw_less);if(check!=order){++world.sort_verify_mismatches;throw std::runtime_error("bucket sort order differs from std::sort");}}
    double sorted_us=sort_take();if(sort_reuse&&!reused){previous_keys[slot_index]=keys;previous_order[slot_index]=order;}
    record_count("sort draws",double(order.size()));record_count("sort keys us",keys_us);record_count("sort compare us",compare_us);record_count("sort sort us",sorted_us);record_count("sort save us",sort_take());record_count("sort reused",reused?1.0:0.0);record_count("sort bucketed",bucketed?1.0:0.0);
    cpu_lap("prepare upload join");upload_job.wait();
    check(vmaFlushAllocation(allocator,slot.instances.memory,0,VK_WHOLE_SIZE),"flush batched world uniforms/instances");if(!world.retained_objects)check(vmaFlushAllocation(allocator,slot.objects.memory,0,VK_WHOLE_SIZE),"flush legacy world objects");
    cpu_lap("prepare voxel resident");prepare_voxel_resident(slot);
    cpu_lap("prepare cascade casters");for(auto& casters:world.current().cascade_casters)casters.clear();
    if(scheduled_shadows)shadow_update_mask|=((1u<<shadow_count)-1)&~shadow_image_mask;
    // Each cascade's list is independent: large frames fill them in parallel, each in draw order.
    auto& caster_lists=world.current().cascade_casters;const auto& caster_draws=world.current().draws;
    auto casters_for=[&](uint32_t c){if(c>=shadow_count||(scheduled_shadows&&!(shadow_update_mask&(1u<<c))))return;auto& list=caster_lists[c];
        const uint8_t resident=voxel_shadow_frame&&c<8?uint8_t(1u<<c):uint8_t(0);
        for(uint32_t i:order){const auto& draw=caster_draws[i];const auto& packet=draw.packet;if(!(packet.flags&(512|8192))&&(packet.reserved&(1u<<c))&&!(draw.resident_cascades&resident))list.push_back(i);}};
    if(parallel_prepare&&order.size()>=1024&&shadow_count>1)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,shadow_count,shadow_count,casters_for);
    else for(uint32_t c=0;c<shadow_count;c++)casters_for(c);
    cpu_lap("prepare indirect");prepare_world_indirect();
    cpu_lap("prepare voxel indexed");prepare_voxel_indexed(slot);
    // CPU fade dependencies must reach GPU conditional view flags before the
    // selector dispatch. Both paths now observe this frame's immutable inputs.
    cpu_lap("prepare spot fades");update_spot_fade_dependencies(slot,object_offsets,instance_offsets);
    cpu_lap("prepare stock run plan");if(opaque_stock.ready)prepare_stock_runs();
    frame_mark("prepare opaque reference");if(opaque_stock.ready)prepare_opaque_reference(cmd,stock_runs_ready?uint32_t(stock_run_draws.size()):0u);gpu_owner_begin_frame();

    frame_mark("prepare shadow reuse");auto merge_shadow=[&](GeometryRecordCounts count){performance.shadow_commands+=count.commands;world.indirect_stats.shadow_groups+=count.groups;world.indirect_stats.grouped_draws+=count.packets;};
    auto emit_cascade=[&](uint32_t c){performance.shadow_commands+=record_voxel_shadow_resident(cmd,slot,c);merge_shadow(record_world_selection(cmd,slot,world.current().cascade_casters[c],int(c),world.indirect_stats.enabled?&world.current().indirect_plans[c+1]:nullptr,world.current().indirect_bases[c+1]));performance.shadow_commands+=record_pass_view(cmd,slot,c+1);};
    performance.sort_us=perf_prepare_take();work.prepare_us=profile_take();critical_prepare.reset();
    // Membership changes must invalidate cached cascades, even with no moving
    // caster left in the packet (e.g. deletion or visibility changes).
    world.shadow_alpha_textures.clear();bool any_dynamic=false;uint64_t caster_signature=14695981039346656037ull;
    auto hash_caster=[&](uint64_t value){caster_signature^=value;caster_signature*=1099511628211ull;};
    if(!scheduled_shadows)for(const auto& draw:world.current().draws){const auto& p=draw.packet;uint32_t stock_membership=p.reserved&((1u<<shadow_count)-1);if((p.flags&(512|8192)) || !stock_membership)continue;if(p.alpha)world.shadow_alpha_textures.insert(p.alpha);any_dynamic|=(p.flags&0x1000000u)!=0;if(p.pipeline>=2560)hash_caster(world_distance_fade_bits());hash_caster(p.mesh);hash_caster(p.pipeline);hash_caster(p.instance_count);hash_caster(stock_membership);hash_caster(p.alpha);hash_caster(p.flags&~0x1000000u);for(float v:p.origin)hash_caster(std::bit_cast<uint32_t>(v));}
    bool reuse_shadows=saved_shadows && !any_dynamic && caster_signature==saved_caster_signature && saved_shadow_count==shadow_count && std::memcmp(saved_shadow_matrices,shadow_matrices,sizeof(saved_shadow_matrices))==0;
    world.cascade_tasks=world.cascade_task_commands=0;
    std::array<sevk_jobs::Group,8> cascade_jobs;std::array<std::array<GeometryRecordCounts,4>,8> chunk_counts{};std::array<double,32> cascade_start_us{},cascade_run_us{};auto cascade_us=[](std::chrono::steady_clock::time_point from){return std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-from).count();};auto cascade_submit=std::chrono::steady_clock::now();double cascade_join_us=0,cascade_occlusion_us=0;
    uint32_t updates=scheduled_shadows?shadow_update_mask:reuse_shadows?0u:(1u<<shadow_count)-1;
    bool parallel=world.parallel_cascades && std::popcount(updates)>1;
    if(parallel){prepare_cascade_commands();for(uint32_t c=0;c<shadow_count;++c)if(updates&(1u<<c)){for(uint32_t k=0;k<world.cascade_chunks[c];++k){sevk_jobs::shared().submit(cascade_jobs[c],sevk_jobs::Cascade,sevk_jobs::Priority::Normal,[this,c,k,chunks=world.cascade_chunks[c],&chunk_counts,&cascade_start_us,&cascade_run_us,cascade_submit,cascade_us]{auto started=std::chrono::steady_clock::now();cascade_start_us[c*4+k]=std::chrono::duration<double,std::micro>(started-cascade_submit).count();chunk_counts[c][k]=record_cascade_secondary(c,k,chunks);cascade_run_us[c*4+k]=cascade_us(started);});}++world.cascade_tasks;}}
    frame_mark("old main ahead start");start_old_main_ahead(slot);frame_mark("csm copies start");start_csm_copies();frame_mark("spot shadows");render_spot_shadows(cmd,slot,object_offsets,instance_offsets);work.spot_us=profile_take();cpu_lap("new main entries start");start_new_main_entries();frame_mark("cascades");
    if(updates){for(uint32_t c=0;c<shadow_count;++c){if(!(updates&(1u<<c)))continue;auto& image=shadow_images[c];shadow_barrier(cmd,image,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT),VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT);
        VkRenderingAttachmentInfo d{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};d.imageView=image.view;d.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;d.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;d.storeOp=VK_ATTACHMENT_STORE_OP_STORE;d.clearValue.depthStencil={1,0};VkRenderingInfo r{VK_STRUCTURE_TYPE_RENDERING_INFO};r.renderArea={{0,0},{shadow_resolution,shadow_resolution}};r.layerCount=1;r.pDepthAttachment=&d;if(parallel)r.flags=VK_RENDERING_CONTENTS_SECONDARY_COMMAND_BUFFERS_BIT;vkCmdBeginRendering(cmd,&r);world_viewport(cmd,shadow_resolution,shadow_resolution);
        if(parallel){GeometryRecordCounts count;{critical_profile::Scope join(critical_profile::CascadeJoin);auto joining=std::chrono::steady_clock::now();cascade_jobs[c].wait();cascade_join_us+=cascade_us(joining);}VkCommandBuffer secondaries[4]{};uint32_t chunks=world.cascade_chunks[c];for(uint32_t k=0;k<chunks;++k){count=chunk_counts[c][k];merge_shadow(count);world.cascade_task_commands+=count.commands;secondaries[k]=cascade_chunk_command(c,k);}vkCmdExecuteCommands(cmd,chunks,secondaries);}else emit_cascade(c);vkCmdEndRendering(cmd);shadow_barrier(cmd,image,VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_DEPTH_BIT,VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT,VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT,(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT),VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);auto occluding=std::chrono::steady_clock::now();render_shadow_occlusion(cmd,slot,c);cascade_occlusion_us+=cascade_us(occluding);}shadow_image_mask|=updates;std::memcpy(saved_shadow_matrices,shadow_matrices,sizeof(saved_shadow_matrices));saved_shadow_count=shadow_count;saved_caster_signature=caster_signature;saved_shadows=true;}auto guest_views=std::chrono::steady_clock::now();render_guest_depth_views(cmd,slot);render_far_sun(cmd,slot);
    {double start_max=0,run_sum=0,run_max=0;for(uint32_t c=0;c<32;++c){start_max=std::max(start_max,cascade_start_us[c]);run_sum+=cascade_run_us[c];run_max=std::max(run_max,cascade_run_us[c]);}uint32_t chunk_total=0;for(uint32_t c=0;c<shadow_count;++c)if(parallel&&(updates&(1u<<c)))chunk_total+=world.cascade_chunks[c];record_count("cascade chunks",double(chunk_total));
        record_count("cascade updates",double(std::popcount(updates)));record_count("cascade parallel",parallel?1.0:0.0);record_count("cascade join us",cascade_join_us);record_count("cascade occlusion us",cascade_occlusion_us);record_count("guest depth views us",cascade_us(guest_views));
        record_count("cascade worker start max us",start_max);record_count("cascade worker run sum us",run_sum);record_count("cascade worker run max us",run_max);}work.shadow_us=profile_take();frame_mark("gbuffer");
    for(uint32_t i=0;i<4;++i){bool d=i==3;barrier(cmd,world.gbuffer[i].handle,world.initialized?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,d?VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL:VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,d?VK_IMAGE_ASPECT_DEPTH_BIT:VK_IMAGE_ASPECT_COLOR_BIT,world.initialized?(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT):VK_PIPELINE_STAGE_2_NONE,world.initialized?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,d?VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT:VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,d?VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT:VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);}
    std::array<VkRenderingAttachmentInfo,7> colors{};for(uint32_t i=0;i<3;++i){colors[i].sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;colors[i].imageView=world.gbuffer[i].view;colors[i].imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;colors[i].loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;colors[i].storeOp=VK_ATTACHMENT_STORE_OP_STORE;}
    colors[0].clearValue.color.float32[3]=1.f;
    // Admitted owners write Target3; stock pipelines leave the unused attachment untouched.
    // Starts the indexed motion replay's actor pass on job workers under the replay's own conditions,
    // after the cascade workers are done so it fills idle workers during GBuffer recording.
    {bool motion_ready=false;for(auto pipeline:world.motion_pipe)motion_ready|=pipeline!=VK_NULL_HANDLE;
        if(motion_ready&&extent.width&&extent.height&&world.gbuffer[3].view&&object_motion_wanted())begin_indexed_motion(slot);}
    bool velocity_frame=gbuffer_velocity_begin(cmd,slot);if(velocity_frame){colors[3].sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;colors[3].imageView=world.motion.view;colors[3].imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;colors[3].loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;colors[3].storeOp=VK_ATTACHMENT_STORE_OP_STORE;colors[3].clearValue=motion_probe_clear();}
    uint32_t color_count=velocity_frame?4u:3u;
    if(velocity_frame)for(uint32_t s=0;s<3;++s){auto& c=colors[4+s];c.sType=VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO;if(!(gbuffer_velocity.attachments&(1u<<s)))continue;c.imageView=world.attach[s].image.view;c.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;c.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;c.storeOp=VK_ATTACHMENT_STORE_OP_STORE;color_count=5+s;}
    VkRenderingAttachmentInfo d{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};d.imageView=world.gbuffer[3].view;d.imageLayout=VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL;d.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;d.storeOp=VK_ATTACHMENT_STORE_OP_STORE;
    VkRenderingInfo r{VK_STRUCTURE_TYPE_RENDERING_INFO};r.renderArea={{0,0},extent};r.layerCount=1;r.colorAttachmentCount=color_count;r.pColorAttachments=colors.data();r.pDepthAttachment=&d;
    // Last frame's rate image (shading_rate.inc); resumed instances copy r, so they keep it.
    r.pNext=shading_rate_attachment();if(shading_rate.enabled)record_count("shading rate attached",r.pNext?1.0:0.0);vkCmdBeginRendering(cmd,&r);world_viewport(cmd,extent.width,extent.height);
    prepare_foliage(slot);
    frame_mark("gbuffer geometry");bool voxel_frame=false;
    const bool main_stats=gpu_pass.stats!=VK_NULL_HANDLE;if(main_stats){vkCmdBeginQuery(cmd,gpu_pass.stats,slot_index,0);gpu_pass.stats_used[slot_index]=true;}
    auto main_packet=[&](uint32_t i,bool record,uint32_t count=0,uint32_t start=0){if(world_voxel(world.current().draws[i].packet.pipeline)){++world.voxel_draws;voxel_frame=true;if(!record&&world.current().draws[i].geometry)voxel_main_indices+=world.current().draws[i].geometry->index_count;}++work.world_draws;work.world_instances+=world.current().draws[i].packet.instance_count;auto type=world.pipelines[world.current().draws[i].packet.pipeline].type;if(type==1)++work.skinned_draws;if(type>=3)++work.cube_draws;++stats.mesh_draws;};
    if(!world.indirect_stats.enabled&&!new_main_pending&&!main_selection_ahead){world.current().main_selection.clear();for(uint32_t i:order)if(!(world.current().draws[i].packet.flags&(4096|8192)))world.current().main_selection.push_back(i);}
    // Ownership changes batching, never the stock OLD/NEW submission boundary.
    for(uint32_t phase=0;phase<(world_new_main_ordered()?4u:5u);++phase){
        // GPU pass timing splits the main geometry by stock phase (the voxel mark falls inside one of them).
        static const char* const phase_marks[]{"gbuffer phase 0","gbuffer phase 1","gbuffer phase 2","gbuffer phase 3","gbuffer phase 4"};
        if(gpu_pass.pool)frame_mark(phase_marks[phase]);
        if(phase<4){record_old_main(cmd,slot,phase,&r);continue;}
        auto count=record_world_selection(cmd,slot,world.current().main_selection,-1,world.indirect_stats.enabled?&world.current().indirect_plans[0]:nullptr,world.current().indirect_bases[0],false,int(phase));
        performance.main_commands+=count.commands;world.indirect_stats.main_groups+=count.groups;world.indirect_stats.grouped_draws+=count.packets;
        performance.main_commands+=record_pass_view(cmd,slot,0,false,nullptr,nullptr,0,nullptr,int(phase));
    }
    if(gpu_pass.pool)frame_mark("gbuffer new main");else cpu_lap("gbuffer new main");if(world_new_main_ordered())record_new_main(cmd,slot,&r);
    cpu_lap("gbuffer counters");for(uint32_t i:world.current().main_selection)main_packet(i,false);
    if(voxel_resident_frame){const uint32_t calls=voxel_resident_calls.exchange(0),parts=voxel_resident_parts.exchange(0);voxels.stats.indexed_runs_total+=calls;voxels.stats.indexed_draws_total+=parts;
        world.voxel_draws+=parts;voxel_frame=voxel_frame||parts>0;{uint64_t indices=0;for(const auto& c:world.current().voxel_resident_commands)indices+=c.indexCount;voxel_main_indices+=indices;}
        record_count("voxel resident calls",double(calls));record_count("voxel resident parts",double(parts));record_count("voxel resident fallbacks",double(voxel_resident_fallbacks.exchange(0)));record_count("voxel bindless groups",double(std::atomic_ref<uint32_t>(world.voxel_bindless_used).load(std::memory_order_relaxed)));}
    if(voxel_shadow_frame){record_count("voxel shadow calls",double(voxel_shadow_calls.exchange(0)));record_count("voxel shadow parts",double(voxel_shadow_parts.exchange(0)));record_count("voxel shadow fallbacks",double(voxel_shadow_fallbacks.exchange(0)));}
    if(voxel_indexed_frame){const uint32_t runs=voxel_indexed_runs.exchange(0),merged=voxel_indexed_draws.exchange(0);voxels.stats.indexed_runs_total+=runs;voxels.stats.indexed_draws_total+=merged;
        record_count("voxel indexed runs",double(runs));record_count("voxel indexed draws",double(merged));record_count("voxel indexed fallbacks",double(voxel_indexed_fallbacks.exchange(0)));}
    if(main_stats)vkCmdEndQuery(cmd,gpu_pass.stats,slot_index);
    if(voxel_frame)++world.voxel_frames;frame_mark("foliage");render_foliage(cmd,slot);gbuffer_velocity_end();vkCmdEndRendering(cmd);frame_mark("object motion");if(object_motion_wanted()){prepare_world_history(slot);render_object_motion(cmd,slot);}else skip_object_motion(cmd,slot);frame_mark("gbuffer attachment");render_gbuffer_attachments(cmd,slot);if(guest.has_simulation){frame_mark("pack simulation");guest_simulate(cmd);}if(guest.has_solid){frame_mark("pack geometry");guest_draw_solids(cmd);}work.main_us=profile_take();
    for(uint32_t i=0;i<4;++i){bool depth=i==3;barrier(cmd,world.gbuffer[i].handle,depth?VK_IMAGE_LAYOUT_DEPTH_ATTACHMENT_OPTIMAL:VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,depth?VK_IMAGE_ASPECT_DEPTH_BIT:VK_IMAGE_ASPECT_COLOR_BIT,depth?VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT|VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT:VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,depth?VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_READ_BIT|VK_ACCESS_2_DEPTH_STENCIL_ATTACHMENT_WRITE_BIT:VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT),VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);}
    frame_mark("occlusion");render_occlusion(cmd,slot);frame_mark("opaque decals");prepare_decals(cmd,slot);render_opaque_decals(cmd,slot);
    frame_mark("environment prepare");prepare_environment(cmd,slot);
    frame_mark("CSM copy");prepare_csm(cmd);frame_mark("probes");render_probes(cmd,slot,object_offsets,instance_offsets);work.probe_us=profile_take();
    critical_profile::Scope critical_lighting(critical_profile::LightingPostRecord,true);
    // Depth/object motion and opaque decal writes are now complete. These
    // framework-owned products must precede AO and deferred-lighting consumers.
    // Mark 7 is internal: public Before/AfterFullscreen phases stay unchanged.
    if(guest.has_early_owned){frame_mark("anomaly early products");guest_replay(cmd,7);}
    frame_mark("postprocess prepare");prepare_postprocess(cmd,slot);
    // About half of the GPU frame lies on each side (see split_frame).
    if(fg_generating.load(std::memory_order_relaxed)&&paced_presents())cmd=split_frame();
    frame_mark("light tile selection");dispatch_light_tiles(cmd,slot);
    frame_mark("shadow resolve");auto lighting=world_light_set(slot);
    auto attachment=[&](Image& image){barrier(cmd,image.handle,world.initialized?VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL:VK_IMAGE_LAYOUT_UNDEFINED,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,world.initialized?(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT):VK_PIPELINE_STAGE_2_NONE,world.initialized?VK_ACCESS_2_SHADER_SAMPLED_READ_BIT:0,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT);VkRenderingAttachmentInfo a{VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO};a.imageView=image.view;a.imageLayout=VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;a.loadOp=VK_ATTACHMENT_LOAD_OP_CLEAR;a.storeOp=VK_ATTACHMENT_STORE_OP_STORE;VkRenderingInfo info{VK_STRUCTURE_TYPE_RENDERING_INFO};info.renderArea={{0,0},extent};info.layerCount=1;info.colorAttachmentCount=1;info.pColorAttachments=&a;vkCmdBeginRendering(cmd,&info);};
    if(post.config.flags&1){render_stock_shadows(cmd,slot);gather_shadow_usage(cmd,slot,0,slot.frame,world.gbuffer[3],extent.width,extent.height);}
    else{attachment(world.shadows);world_fullscreen(cmd,world.resolve,lighting,world.light_pipeline_layout);vkCmdEndRendering(cmd);barrier(cmd,world.shadows.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT),VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);}
    // Stock MyLightsRendering.Render accumulates points, spots, then
    // directional/environment. Preserve the order of packed-HDR rounding.
    frame_mark("ray sun visibility");trace_hardware_rays(cmd);frame_mark("deferred lighting");attachment(world.hdr);world.lighting_stage_valid=0;post_note_execution(257);world_fullscreen(cmd,world.lights[1],(post.lighting[1].layout?world_light_set(slot,false,257):lighting),native_light_layout(257));capture_lighting_stage(cmd,1);work.lighting_passes+=2;
    frame_mark("lighting spots");uint32_t spot_index=0;for(uint32_t i=0;i<light_count;++i)if(lights[i].flags&1){auto config=find_spot(i);uint32_t stage_id=config&&(config->flags&1)?259u:258u;auto set=world_light_set(slot,true,stage_id);if(config){world_write_image(set,141,textures.at(config->cookie).image.view);if(config->cookie)++spots.stats.cookies;if(config->flags&1)world_write_image(set,142,spots.images[i].view);}post_note_execution(config && (config->flags&1)?259:258);
        VkRect2D area{};bool visible=!spot_scissor_enabled||spot_scissor(lights[i],area);uint32_t offset=static_cast<uint32_t>(world_align(208)*spot_index++);
        spot_full_pixels+=uint64_t(extent.width)*extent.height;if(!visible)continue;if(spot_scissor_enabled)spot_scissor_pixels+=uint64_t(area.extent.width)*area.extent.height;
        world_fullscreen(cmd,world.lights[config && (config->flags&1)?3:2],set,native_light_layout(stage_id),offset,spot_scissor_enabled?&area:nullptr);++work.lighting_passes;}
    if(spot_scissor_enabled){VkRect2D full{{0,0},{extent.width,extent.height}};vkCmdSetScissor(cmd,0,1,&full);}
    record_count("spot full kpixels",double(spot_full_pixels)/1000);record_count("spot scissor kpixels",double(spot_scissor_pixels)/1000);spot_full_pixels=spot_scissor_pixels=0;
    frame_mark("lighting sun");capture_lighting_stage(cmd,2);post_note_execution(256);world_fullscreen(cmd,world.lights[0],(post.lighting[0].layout?world_light_set(slot,false,256):lighting),native_light_layout(256));capture_lighting_stage(cmd,0);capture_lighting_terms(cmd,lighting);vkCmdEndRendering(cmd);frame_mark("lighting tail");tenant_execute(cmd);guest_replay(cmd,1);frame_mark("environment");render_environment(cmd,slot);guest_replay(cmd,2);frame_mark("flares");render_flares(cmd,slot);frame_mark("transparency");render_transparency(cmd,slot);guest_replay(cmd,3);frame_mark("postprocess");barrier(cmd,world.hdr.handle,VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,VK_IMAGE_ASPECT_COLOR_BIT,VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT,VK_ACCESS_2_COLOR_ATTACHMENT_WRITE_BIT,(VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT)|VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);if(shading_rate.enabled){frame_mark("shading rate");build_shading_rate(cmd);frame_mark("postprocess body");}render_postprocess(cmd,slot);work.tail_us=profile_take();gpu_owner_finish_frame(cmd,slot);world.initialized=true;++work.world_frames;
}
void compose_world(){
    if(world.compose_format!=color_format){wait(next_completion);vkDestroyPipeline(device,world.compose,nullptr);world.compose={};auto shader=world_file_shader("world_compose_ps");
        try{world.compose=world_graphics(world.fullscreen,"__vertex_shader",shader,"main",world.light_pipeline_layout,{{0,24,VK_VERTEX_INPUT_RATE_VERTEX}},world.fullscreen_attributes,&color_format,1,true,false,false,true);world.compose_format=color_format;vkDestroyShaderModule(device,shader,nullptr);}catch(...){vkDestroyShaderModule(device,shader,nullptr);throw;}}
    auto& slot=world.slots[slot_index];float dimensions[]{float(world.width),float(world.height),float(extent.width),float(extent.height),hdr_active?1.f:0.f,0,0,0};std::memcpy(slot.dimensions.mapped,dimensions,32);check(vmaFlushAllocation(allocator,slot.dimensions.memory,0,32),"flush composition dimensions");
    // Colour-only compose (SE_VULKAN_COMPOSE_COLOR_ONLY=0 always writes depth): the resampled scene depth is read only by
    // frame meshes, depth-tested debug lines and output billboards; without them the compose skips the depth write.
    static const bool colour_only=env_flag("SE_VULKAN_COMPOSE_COLOR_ONLY",true);
    bool compose_depth=!colour_only||!post.compose_color||!frame_meshes.empty()||!frame_lines[0].empty()||(world.current().queued&&has_output_billboards());
    frame_mark("world compose");auto set=world_light_set(slot);if(display_state.compose)world_write_image(set,152,display_state.compose);world_fullscreen(slots[slot_index].command,post.output?(compose_depth?post.compose:post.compose_color):world.compose,set,world.light_pipeline_layout);
    vkCmdBindDescriptorSets(slots[slot_index].command,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline_layout,0,1,&slots[slot_index].descriptor,0,nullptr);vkCmdBindDescriptorSets(slots[slot_index].command,VK_PIPELINE_BIND_POINT_GRAPHICS,pipeline_layout,2,1,&shadow_descriptor,0,nullptr);
}
