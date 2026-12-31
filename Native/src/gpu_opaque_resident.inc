static_assert(sizeof(SevkGpuSceneActor)==696);
// Owner of published slots that hold no registered actor (spares and in-place tombstones); they are invisible.
static constexpr uint32_t gpu_tombstone_owner=UINT32_MAX;static_assert(sizeof(SevkGpuRootPose)==112);
uint64_t register_gpu_scene_model(const SevkPassPart* parts,uint32_t count,uint32_t old,const SevkOldPartOrder* orders=nullptr){
    if(recording||!opaque_caps.enabled||old>1||!parts||!count||count>4096)throw std::runtime_error("invalid resident GPU model registration");gpu_scene::Model model;model.old=old!=0;
    for(uint32_t i=0;i<count;i++){auto& p=parts[i];auto found=world.meshes.find(p.mesh);if(p.reserved||p.flags>15||found==world.meshes.end()||uint64_t(p.first)+p.count>found->second.index_count||p.shader>=(old?2592u:20u) || (old && world_unfade(p.shader)>=32))throw std::runtime_error("invalid resident model geometry/state");
        auto& mesh=found->second;if(mesh.vertex_stride!=sizeof(SevkWorldVertex)||mesh.vertex_offset%sizeof(SevkWorldVertex)||mesh.vertex_offset/sizeof(SevkWorldVertex)>INT32_MAX)throw std::runtime_error("resident model requires stock shared vertex geometry");for(auto id:{p.colour,p.normal,p.extensions,p.alpha})if(!textures.count(id))throw std::runtime_error("resident material binding missing");
        uint32_t colour=old?p.shader:p.shader<4?p.shader:12+p.shader-4,depth=old?32+world_base_pipeline(p.shader):4+bool(p.flags&1),forward=old?64+p.shader:8+p.shader;
        auto& main=old?opaque_stock.older[colour]:opaque_stock.newer[colour];auto& ds=old?opaque_stock.older[depth]:opaque_stock.newer[depth];if(!main.back||(!(p.flags&4)&&!ds.back))throw std::runtime_error("resident model shader not admitted");
        bool ff=!(p.flags&8);if(ff){if((!old&&p.shader>=4)||forward>=(old?2656u:28u) || (old && world_unfade(forward)>=96)||!(old?opaque_stock.older[forward]:opaque_stock.newer[forward]).back)throw std::runtime_error("resident forward shader not admitted");}
        model.parts.push_back({{p.mesh,mesh.ray_stamp,(uint64_t)mesh.vertices.handle,(uint64_t)mesh.indices.handle,p.first,p.count,int32_t(mesh.vertex_offset/sizeof(SevkWorldVertex))},{p.material,colour,depth,ff?forward:UINT32_MAX,(p.flags&2)?1u:0u,{p.colour,p.normal,p.extensions,p.alpha}},true,!(p.flags&4),ff,bool(p.flags&1)});
        if(orders){validate_old_order(orders[i]);if(!old&&orders[i].valid)throw std::runtime_error("NEW resident model supplied OLD identity");model.parts.back().old_order=orders[i];}
    }return gpu_resident.registry.register_model(std::move(model));
}
gpu_scene::Actor gpu_scene_actor_input(const SevkGpuSceneActor& input,const SevkOpaqueAppearance* appearances,uint32_t count){
    bool replace=input.appearance_count!=UINT32_MAX;
    if(input.size!=sizeof(input)||input.abi_version!=SEVK_ABI_VERSION||(replace&&input.appearance_count>gpu_opaque::appearance_limit)||input.appearance_first>count||(replace&&input.appearance_count>count-input.appearance_first)||(!appearances&&count))throw std::runtime_error("invalid resident actor source commit");
    gpu_scene::Actor actor;actor.input=input.input;actor.family=input.family;actor.source=input.source;actor.group=input.group;actor.source_first=input.source_first;actor.source_count=input.source_count;actor.selector=input.selector;std::copy_n(input.object,128,actor.object.begin());
    actor.root_bound=(input.root_flags&1)!=0;if(actor.root_bound){actor.root_owner=input.root_owner;std::copy_n(input.root_relative,12,actor.root_relative.begin());actor.root_scale=input.root_scale;std::copy_n(input.root_local_min,3,actor.root_local_min.begin());std::copy_n(input.root_local_max,3,actor.root_local_max.begin());}
    actor.replace_appearance=replace;for(uint32_t i=0;replace&&i<input.appearance_count;i++){auto& p=appearances[input.appearance_first+i];gpu_scene::Appearance a;a.material=p.material;a.visible=p.visible;for(uint32_t c=0;c<4;c++)a.colour[c]=uint16_t(p.colour[c/2]>>(16*(c%2)));std::copy_n(p.old_colour,4,a.old_colour.begin());actor.appearances.push_back(a);}return actor;
}
void publish_gpu_scene(uint32_t views,uint32_t references,uint32_t draws){
    critical_profile::Scope profile(critical_profile::PassPublish,true);GpuSceneCostScope total_cost(gpu_scene_costs,GpuSceneCosts::PublishTotal);
    // QueueWorld has latched the previous submission before BeginFrame opens it.
    // Waiting only for a recording misses that interval and destroys its queued
    // GPU inputs. Keep the old topology until the launch consumes the frame.
    {GpuSceneCostScope idle_cost(gpu_scene_costs,GpuSceneCosts::PublishIdle);wait_scene_idle();}
    // Two build stages: stage A's lazily opened upload batch is submitted here, before the topology binds its meshes.
    if(build_stages&&batching_uploads&&!frame_open())end_uploads();
    if(frame_open()||batching_uploads||!opaque_caps.enabled)throw std::runtime_error("resident publication outside owner epoch");auto& resident=gpu_resident;
    lazy_batch_suppressed=true;struct Unsuppress{bool& flag;~Unsuppress(){flag=false;}} unsuppress{lazy_batch_suppressed};
    if(resident.published&&opaque_reference.initialized){wait(next_completion);check(vmaInvalidateAllocation(allocator,opaque_reference.selectors.memory,0,opaque_reference.selectors.bytes),"capture completed selectors for topology replacement");auto states=static_cast<const SevkOpaqueSelector*>(opaque_reference.selectors.mapped);for(uint32_t i=0;i<resident.upload.handles.size();i++)if(resident.registry.contains(resident.upload.handles[i]))resident.registry.selector_handoff(resident.upload.handles[i],states[i]);}
    gpu_scene::Upload upload;{GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::Snapshot);// A retained family whose geometry was replaced since cannot be published without actors to re-register it.
        if(gpu_retain_families)resident.registry.prune_retained([&](const gpu_scene::Family& family){for(auto& model:family.levels)for(auto& part:model->parts){auto it=world.meshes.find(part.geometry.mesh);
            if(it==world.meshes.end()||opaque_stock.held.contains(part.geometry.mesh)||it->second.ray_stamp!=part.geometry.generation||(uint64_t)it->second.vertices.handle!=part.geometry.vertex_page||(uint64_t)it->second.indices.handle!=part.geometry.index_page)return false;}return true;});
        upload=resident.registry.upload(gpu_retain_families);
        // Retained families never cost the publication its texture or part budget.
        if(resident.registry.retained()&&(upload.textures.size()>opaque_caps.texture_capacity||upload.parts.size()>UINT32_MAX/4)){resident.registry.drop_retained();upload=resident.registry.upload(false);}}if(upload.actors.empty())throw std::runtime_error("empty resident GPU publication");
    // Preflight retained source identity before allocating a new topology. These
    // are shared world allocations, never copied geometry for another consumer.
    for(auto& family:upload.source.families)for(auto& model:family->levels)for(auto& part:model->parts){auto it=world.meshes.find(part.geometry.mesh);if(it==world.meshes.end()||it->second.ray_stamp!=part.geometry.generation||(uint64_t)it->second.vertices.handle!=part.geometry.vertex_page||(uint64_t)it->second.indices.handle!=part.geometry.index_page)throw std::runtime_error("resident model geometry generation changed");}
    // Spare slots and source rows let later frames add and remove actors in place (gpu_scene_place_members)
    // instead of republishing the whole topology. Each spare copies a live actor's family, so its reserved
    // capacity follows the population; it is invisible, owned by no registered actor, and casts nothing.
    // A capacity refusal leaves the live publication as it was: these are the only resident fields touched before it.
    auto kept_free_slots=resident.free_slots;const uint32_t kept_source_used=resident.source_used;
    auto restore_on_refusal=[&]{resident.free_slots=std::move(kept_free_slots);resident.source_used=kept_source_used;};
    resident.free_slots.clear();uint32_t live=uint32_t(upload.actors.size());uint32_t spares=0;
    const size_t live_objects=upload.objects.size(),live_updates=upload.appearance_updates.size(),live_sources=upload.sources.size();
    // Only with derived capacity: a caller that sizes references/draws itself gets exactly its actors.
    if(gpu_resident_deltas&&gpu_in_place&&!references&&!draws){const char* v=std::getenv("SE_VULKAN_GPU_OPAQUE_SPARE_SLOTS");spares=v?uint32_t(std::strtoul(v,nullptr,10)):std::max(64u,live/4);spares=std::min(spares,std::max(64u,live/2));}
    for(uint32_t k=0;k<spares;k++){uint32_t from=k%live;auto a=upload.actors[from];a.flags&=~(1u|8u|16u);a.owner=gpu_tombstone_owner;a.generation=resident.registry.reserve_generation();a.hidden_views[0]=a.hidden_views[1]=0;a.appearance_count=0;
        uint32_t index=uint32_t(upload.actors.size());upload.actors.push_back(a);upload.handles.push_back(0);upload.selectors.push_back({});upload.source.actors.push_back({});
        upload.objects.insert(upload.objects.end(),upload.objects.begin()+size_t(from)*128,upload.objects.begin()+size_t(from)*128+128);upload.appearance_updates.push_back({index,uint32_t(upload.appearances.size()),0,0});resident.free_slots.push_back(index);}
    // Spare source rows absorb new instance sources in place (gpu_scene_append_sources). A publication forced by running
    // out of them (sustained combat rebuilds damaged cells' instance buffers) doubles the reserve for the next one.
    // The reserve stays within the device's source-table range (init refuses more), so spares never cost a publication.
    if(resident.source_rows_exhausted){resident.source_spare_scale*=2;resident.source_rows_exhausted=false;}
    resident.source_used=uint32_t(upload.sources.size()/64);
    if(spares){uint64_t limit=opaque_range/64,used=resident.source_used,want=std::max<uint64_t>(1024,used/2)*resident.source_spare_scale;uint64_t room=limit>used?limit-used:0;
        if(want>room){want=room;resident.source_spare_scale=std::max<uint32_t>(1,resident.source_spare_scale/2);}upload.sources.resize(upload.sources.size()+64ull*want);}
    bool derived=!references||!draws;
    auto derive=[&]{uint64_t refs=0,commands=upload.parts.size()*2ull;for(auto& actor:upload.actors){auto& f=upload.families[actor.family];uint32_t colour=0,depth=0;for(uint32_t lod=0;lod<=f.threshold_count;lod++){uint32_t c=0,d=0;for(uint32_t p=f.first_part;p<f.first_part+f.part_count;p++)if(upload.parts[p].lod==lod){c+=bool(upload.parts[p].flags&2);d+=bool(upload.parts[p].flags&1);}colour=std::max(colour,c);depth=std::max(depth,d);}refs+=(actor.flags&2)?uint64_t(std::max(colour,depth))*2*views:uint64_t(colour)*8+uint64_t(depth)*(views>7?views-7:views);}{std::vector<uint32_t> olds(upload.families.size());for(auto& actor:upload.actors)if(actor.flags&2)++olds[actor.family];for(uint32_t f=0;f<olds.size();f++)commands+=upload.families[f].part_count*2ull*old_range_slots(olds[f],spares!=0);}if(refs>UINT32_MAX||commands>UINT32_MAX)throw gpu_opaque::CapacityError("resident capacity overflow");references=std::max(1u,uint32_t(refs));draws=std::max(1u,uint32_t(commands));};
    gpu_observed_references=false;
    try{if(derived){derive();
        // Spares never cost the publication: past the reference or argument storage limits, publish without them.
        if(spares&&((!gpu_visible_sizing&&references>opaque_range/128-1)||uint64_t(draws)*views>opaque_range/32)){spares=0;resident.free_slots.clear();
            upload.actors.resize(live);upload.handles.resize(live);upload.selectors.resize(live);upload.source.actors.resize(live);upload.objects.resize(live_objects);upload.appearance_updates.resize(live_updates);upload.sources.resize(live_sources);derive();}
        // Headroom so in-place additions heavier than the actors they replace still fit, within the storage limits.
        if(spares){references=uint32_t(std::min<uint64_t>(uint64_t(references)*5/4+1024,opaque_range/128-1));draws=uint32_t(std::min<uint64_t>(uint64_t(draws)*5/4+256,opaque_range/32/std::max(1u,views)));}
        // Visible-based sizing: past the floor, reserve what the GPU has emitted rather than every part in every view.
        gpu_reference_worst=references;
        if(gpu_visible_sizing&&references>gpu_reference_floor){
            uint64_t target=std::max({gpu_reference_floor,opaque_reference_peak.load()*2,opaque_reference_grow_to});target=std::min<uint64_t>(target,opaque_range/128-1);
            if(target<references){references=uint32_t(target);gpu_observed_references=true;}}}}catch(const gpu_opaque::CapacityError&){restore_on_refusal();throw;}
    SevkOpaqueReferenceConfig config{};config.size=sizeof(config);config.abi_version=SEVK_ABI_VERSION;config.actor_count=uint32_t(upload.actors.size());config.family_count=uint32_t(upload.families.size());config.part_count=uint32_t(upload.parts.size());config.view_count=views;config.source_count=uint32_t(upload.sources.size()/64);config.reference_capacity=references;config.draw_capacity=draws;config.reserved=uint32_t(upload.batches.size());config.actors=upload.actors.data();config.families=upload.families.data();config.parts=upload.parts.data();config.source_instances=upload.sources.data();config.material_textures=upload.textures.data();config.material_count=uint32_t(upload.textures.size());
    gpu_range_headroom=spares!=0;try{init_opaque_reference(config,true);}catch(const gpu_opaque::CapacityError&){gpu_range_headroom=gpu_observed_references=false;restore_on_refusal();throw;}catch(...){gpu_range_headroom=gpu_observed_references=false;throw;}gpu_range_headroom=gpu_observed_references=false;opaque_reference_grow_to=0;set_opaque_stock_batches(upload.batches.data(),uint32_t(upload.batches.size()),upload.part_meshes.data(),uint32_t(upload.part_meshes.size()),upload.objects.data(),uint32_t(upload.objects.size()));
    update_opaque_reference_appearances(upload.appearance_updates.data(),uint32_t(upload.appearance_updates.size()),upload.appearances.data(),uint32_t(upload.appearances.size()));
    for(uint32_t i=0;i<upload.selectors.size();i++)std::memcpy(static_cast<uint8_t*>(opaque_reference.selectors.mapped)+i*sizeof(SevkOpaqueSelector),&upload.selectors[i],sizeof(SevkOpaqueSelector));check(vmaFlushAllocation(allocator,opaque_reference.selectors.memory,0,opaque_reference.selectors.bytes),"publish resident selector handoff");
    resident.group_actors.clear();resident.queries.clear();for(uint32_t i=0;i<upload.source.actors.size();i++){auto& actor=upload.source.actors[i];if(actor.input.group){auto& members=resident.group_actors[actor.input.group];if(members.empty())resident.queries.push_back({actor.input.group,0,actor.input.input.owner,0});members.push_back(i);}}
    resident.actor_indices.clear();resident.family_indices.clear();resident.source_offsets.clear();
    for(uint32_t i=0;i<upload.handles.size();i++)if(upload.handles[i])resident.actor_indices.emplace(upload.handles[i],i); // spares hold handle 0
    for(uint32_t i=0;i<upload.source.families.size();i++)resident.family_indices.emplace(upload.source.families[i],i);
    uint32_t source_offset=0;for(auto& source:upload.source.sources){resident.source_offsets.emplace(source,source_offset);source_offset+=uint32_t(source->bytes.size()/64);}
    // The new table holds only referenced sources, packed: nothing is retired or reclaimable.
    resident.source_refs.clear();resident.source_unrefs.clear();resident.source_rows.reset();for(auto& actor:upload.source.actors)if(actor.source)++resident.source_refs[actor.source.get()];
    resident.topology_counts=resident.registry.topology_counts();
    if(gpu_retain_families)resident.registry.retain(upload.source.families);
    resident.topology=upload.source.topology;resident.revision=upload.source.revision;resident.upload=std::move(upload);resident.registry.acknowledge(resident.revision);resident.published=true;++resident.publications;
}
// Rebinding an actor to already published immutable tables does not replace
// buffers, descriptor sets, selectors or retained light images. Prove the
// complete output budget before touching committed inputs. New tables or a
// capacity boundary use the explicit cold publication path.
bool gpu_scene_patch_bindings(const std::vector<gpu_scene::ResidentActor>& changed){
    GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::OwnedBindings);
    auto& resident=gpu_resident;auto& r=opaque_reference;
    struct Patch {uint32_t family,first,count;std::shared_ptr<const gpu_scene::Family> replacement;std::vector<std::array<uint64_t,4>> textures;};
    std::vector<Patch> patches;std::set<uint32_t> replaced;
    auto next_indices=resident.family_indices;
    for(auto& actor:changed){if(next_indices.contains(actor.family))continue;
        if(!gpu_owned_inputs)return false;auto index=resident.actor_indices.find(actor.handle);if(index==resident.actor_indices.end())return false;
        uint32_t family=resident.upload.actors[index->second].family;auto& previous=resident.upload.source.families[family];
        if(replaced.contains(family)||resident.registry.family_in_use(previous)||!gpu_scene::compatible_bindings(*previous,*actor.family))return false;
        auto bindings=gpu_scene::binding_textures(*actor.family);auto& input=r.family_inputs[family];if(bindings.size()!=input.part_count)return false;
        for(auto& entry:bindings)for(uint64_t texture:entry)if(!textures.contains(texture))return false;
        replaced.insert(family);next_indices.erase(previous);next_indices.emplace(actor.family,family);patches.push_back({family,input.first_part,input.part_count,actor.family,std::move(bindings)});
    }
    auto prospective=r.actors;bool geometry_changed=false;
    for(auto& actor:changed){auto family=next_indices.find(actor.family);if(family==next_indices.end())return false;
        auto index=resident.actor_indices.at(actor.handle);auto input=actor.input.input;input.family=family->second;input.source_first=actor.source?resident.source_offsets.at(actor.source)+actor.input.source_first:0;input.source_count=actor.input.source_count;
        geometry_changed|=input.family!=prospective[index].family||((input.flags^prospective[index].flags)&2)!=0;prospective[index]=input;}
    if(geometry_changed){try{validate_opaque_reference_capacity(prospective);}catch(const std::runtime_error&){return false;}}
    if(patches.empty())return true;
    try{validate_opaque_stock_geometry();}catch(const std::runtime_error&){return false;}
    // Plan every descriptor index and part change before committing. Descriptor
    // and part tables are applied to each slot only after its fence completes.
    auto next_materials=r.material_ids;std::vector<uint32_t> references(next_materials.size());
    for(auto& part:r.gpu_part_inputs)for(uint32_t texture:part.textures)++references.at(texture);
    for(auto& patch:patches)for(uint32_t p=patch.first;p<patch.first+patch.count;p++)for(uint32_t texture:r.gpu_part_inputs[p].textures)--references[texture];
    for(uint32_t t=1;t<references.size();t++)if(!references[t])next_materials[t]=0;
    struct PartBinding {uint32_t part;std::array<uint32_t,4> indices;};std::vector<PartBinding> bindings;
    for(auto& patch:patches)for(uint32_t p=0;p<patch.count;p++){PartBinding binding{patch.first+p,{}};
        for(uint32_t n=0;n<4;n++){uint64_t texture=patch.textures[p][n];auto found=std::find(next_materials.begin(),next_materials.end(),texture);
            uint32_t at;if(found!=next_materials.end())at=uint32_t(found-next_materials.begin());else{auto free=std::find(references.begin()+1,references.end(),0u);if(free==references.end())return false;at=uint32_t(free-references.begin());next_materials[at]=texture;}
            ++references[at];binding.indices[n]=at;}bindings.push_back(binding);}
    for(auto& slot:r.slots)slot.pending_parts.reserve(slot.pending_parts.size()+patches.size());
    resident.family_indices=std::move(next_indices);note_material_slots(r.material_ids,next_materials);r.material_ids=std::move(next_materials);r.materials_checked=UINT64_MAX;
    for(auto& binding:bindings)for(uint32_t n=0;n<4;n++){r.part_inputs[binding.part].textures[n]=binding.indices[n];r.gpu_part_inputs[binding.part].textures[n]=binding.indices[n];resident.upload.parts[binding.part].textures[n]=binding.indices[n];}
    std::set<const gpu_scene::Family*> superseded;
    for(auto& patch:patches){superseded.insert(resident.upload.source.families[patch.family].get());resident.upload.source.families[patch.family]=patch.replacement;for(auto& slot:r.slots)slot.pending_parts.emplace_back(patch.first,patch.count);}
    resident.registry.prune_retained([&](const gpu_scene::Family& family){return !superseded.contains(&family);});
    return true;
}
// A batch range overflow re-cuts the existing per-view argument arena instead of republishing the topology.
// Every part of a batch shares its batch range, so only the range table and each part's draw_first/draw_capacity
// change. Owned inputs give each frame slot its own parts table: frames in flight keep the old cut with their old
// table, and each slot takes the new table (pending_parts) when its next frame latches, after the idle wait that
// also guards binding patches. Returns false, changing nothing, when even an exact cut does not fit the arena.
bool gpu_scene_repartition_ranges(const std::vector<SevkOpaqueActor>& actors){
    auto& r=opaque_reference;if(!gpu_owned_inputs||!gpu_resident_deltas||r.ranges.empty())return false;
    GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::RangeRepartition);
    std::vector<uint32_t> old_counts(r.family_inputs.size());for(auto& a:actors)if(a.flags&2)++old_counts.at(a.family);
    // Room for further in-place growth first, then the modest reserve, then exactly what the actors need.
    for(int level=2;level>=0;--level){
        std::vector<uint64_t> capacity(r.batch_count);
        for(auto& part:r.part_inputs){uint64_t n=old_counts[part.family];uint64_t slots=level==2&&n?n+std::max<uint64_t>(n/2,32):level==1?old_range_slots(uint32_t(n),true):n;capacity[part.reserved]+=2+2*slots;}
        uint64_t total=0;bool fits=true;for(auto c:capacity){if(c>opaque_caps.max_draw_count){fits=false;break;}total+=c;}
        if(!fits||total>r.draw_capacity)continue;
        wait_scene_idle();
        uint64_t first=0;for(uint32_t b=0;b<r.batch_count;b++){r.ranges[b].first=uint32_t(first);r.ranges[b].capacity=uint32_t(capacity[b]);first+=capacity[b];}
        for(uint32_t p=0;p<r.part_inputs.size();p++){auto& range=r.ranges[r.part_inputs[p].reserved];r.part_inputs[p].draw_first=range.first;r.part_inputs[p].draw_capacity=range.capacity;
            if(p<r.gpu_part_inputs.size()){r.gpu_part_inputs[p].draw_first=range.first;r.gpu_part_inputs[p].draw_capacity=range.capacity;}}
        for(auto& slot:r.slots)slot.pending_parts.emplace_back(0,uint32_t(r.part_inputs.size()));
        ++gpu_resident.repartitions;return true;
    }
    return false;
}
// New families join the published topology in place instead of republishing it, which cost about 110 ms of the build
// thread on Pertam (6,350 actors) for each family first seen in flight. A publication with spare slots leaves room for
// families, parts, batches and role lists (init_opaque_reference); an appended family's rows, role lists and batches
// lie past the published ones, so frames in flight never read them, and each slot takes the new part rows when it
// next latches. New batches start with empty argument ranges: the placement that follows re-cuts them
// (gpu_scene_repartition_ranges). Everything is planned first; returns false, changing nothing, when the families do
// not fit, and the caller republishes as before. SE_VULKAN_GPU_OPAQUE_APPEND_FAMILIES=0 always republishes.
bool gpu_scene_append_families(const std::vector<gpu_scene::ResidentActor>& changed){
    auto& resident=gpu_resident;auto& r=opaque_reference;auto& stock=opaque_stock;
    if(!gpu_append_families||!gpu_resident_deltas||!gpu_in_place||!gpu_owned_inputs||!resident.published||!r.initialized||!r.stock_geometry||!stock.ready)return false;
    std::vector<std::shared_ptr<const gpu_scene::Family>> added;std::set<const gpu_scene::Family*> seen;
    // Only new actors' families: a published actor moving to a new family takes the binding patch (which keeps the family
    // count, and so needs no append) or republishes.
    for(auto& a:changed)if(resident.actor_indices.contains(a.handle))continue;else if(a.family&&!resident.family_indices.contains(a.family)&&seen.insert(a.family.get()).second)added.push_back(a.family);
    if(added.empty())return false;
    GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::AppendFamilies);std::optional<GpuSceneCostScope> plan_cost(std::in_place,gpu_scene_costs,GpuSceneCosts::AppendFamiliesPlan);
    const uint32_t first_family=uint32_t(r.family_inputs.size()),first_part=r.part_count,first_batch=r.batch_count;
    if(uint64_t(first_family)+added.size()>r.family_capacity)return false;
    // Batches: an existing key keeps its batch; a new key appends one.
    std::map<gpu_scene::BatchKey,uint32_t> batch_index;for(uint32_t b=0;b<resident.upload.source.batches.size();b++)batch_index.emplace(resident.upload.source.batches[b],b);
    if(batch_index.size()!=r.batch_count)return false;
    std::vector<gpu_scene::BatchKey> new_keys;std::vector<OpaqueStockState::Batch> new_batches;bool fits=true;
    auto batch_of=[&](const gpu_scene::BatchKey& key,const gpu_scene::Part& part){auto [it,inserted]=batch_index.emplace(key,first_batch+uint32_t(new_keys.size()));
        if(inserted){new_keys.push_back(key);SevkOpaqueStockBatch input{part.geometry.mesh,key.old?1u:0u,key.colour,key.depth,key.forward,key.flags,0};auto found=world.meshes.find(input.mesh);
            if(found==world.meshes.end()||input.main_pipeline>=(input.old?2656u:28u)||input.depth_pipeline>=(input.old?2656u:28u)||(input.old&&(world_unfade(input.main_pipeline)>=96||world_unfade(input.depth_pipeline)>=96))){fits=false;new_batches.push_back({input});}
            else{auto& main=input.old?stock.older[input.main_pipeline]:stock.newer[input.main_pipeline];auto& depth=input.old?stock.older[input.depth_pipeline]:stock.newer[input.depth_pipeline];if(!main.back||!depth.back)fits=false;
                new_batches.push_back({input,found->second.vertices.handle,found->second.indices.handle});}}
        return it->second;};
    // Material slots, as a binding patch takes them: a texture already resident keeps its slot, a new one takes a free one.
    auto next_materials=r.material_ids;std::vector<uint32_t> references(next_materials.size());
    for(auto& part:r.gpu_part_inputs)for(uint32_t texture:part.textures)++references.at(texture);
    auto texture_of=[&](uint64_t id)->uint32_t{if(!id)return 0;if(!textures.contains(id)){fits=false;return 0;}
        auto found=std::find(next_materials.begin()+1,next_materials.end(),id);uint32_t at;
        if(found!=next_materials.end())at=uint32_t(found-next_materials.begin());
        else{auto free=std::find(references.begin()+1,references.end(),0u);if(free==references.end()){fits=false;return 0;}at=uint32_t(free-references.begin());next_materials[at]=id;}
        ++references[at];return at;};
    std::vector<SevkOpaqueFamily> families;std::vector<SevkOpaquePart> parts;std::vector<uint64_t> meshes;
    for(uint32_t k=0;k<added.size()&&fits;k++)families.push_back(gpu_scene::emit_family(*added[k],first_family+k,first_part,parts,meshes,batch_of,texture_of));
    if(!fits||parts.empty()||uint64_t(first_part)+parts.size()>r.part_capacity||uint64_t(first_batch)+new_batches.size()>r.batch_capacity)return false;
    // The publication's family and part rules (init_opaque_reference), and the stock part derivation (set_opaque_stock_batches).
    for(auto& family:families){if(family.threshold_count>16||!family.part_count)return false;float last=-1;for(uint32_t l=0;l<family.threshold_count;l++){float value=family.thresholds[l];if(!std::isfinite(value)||value<0||value<last)return false;last=value;}
        std::vector<bool> ready(family.threshold_count+1);for(uint32_t p=family.first_part;p<family.first_part+family.part_count;p++){auto& part=parts[p-first_part];
            if(part.lod>family.threshold_count||!part.index_count||part.index_count%3||part.first_index%3||!(part.flags&3)||(part.flags&~63u)||((part.flags&12)==12)||((part.flags&12)&&!part.coverage_count)||part.coverage_count>32)return false;ready[part.lod]=true;}
        if(std::any_of(ready.begin(),ready.end(),[](bool value){return !value;}))return false;}
    std::vector<SevkOpaquePart> derived=parts;std::vector<OpaqueStockState::Geometry> geometry;std::unordered_set<uint64_t> geometry_ids;for(auto& g:stock.geometry)geometry_ids.insert(g.id);
    for(size_t p=0;p<derived.size();p++){auto& part=derived[p];auto it=world.meshes.find(meshes[p]);if(it==world.meshes.end()||uint64_t(part.first_index)+part.index_count>it->second.index_count)return false;
        auto& mesh=it->second;auto& batch=part.reserved<first_batch?stock.batches[part.reserved]:new_batches[part.reserved-first_batch];
        if(mesh.vertex_stride!=sizeof(SevkWorldVertex)||mesh.vertices.handle!=batch.vertices||mesh.indices.handle!=batch.indices||mesh.vertex_offset%sizeof(SevkWorldVertex)||mesh.index_offset%4||mesh.vertex_offset/sizeof(SevkWorldVertex)>INT32_MAX||mesh.index_offset/4+part.first_index>UINT32_MAX)return false;
        part.padding=batch.input.old&&batch.input.depth_pipeline>=2560?1u:0u;part.first_index+=uint32_t(mesh.index_offset/4);part.vertex_offset=int32_t(mesh.vertex_offset/sizeof(SevkWorldVertex));
        if(part.reserved<first_batch){part.draw_first=r.ranges[part.reserved].first;part.draw_capacity=r.ranges[part.reserved].capacity;}
        if(geometry_ids.insert(meshes[p]).second)geometry.push_back({meshes[p],mesh.ray_stamp,mesh.vertices.handle,mesh.indices.handle,mesh.vertex_offset,mesh.index_offset});}
    for(size_t p=0;p<parts.size();p++){parts[p].draw_first=derived[p].draw_first;parts[p].draw_capacity=derived[p].draw_capacity;}
    std::vector<uint32_t> role_words;std::vector<std::array<uint32_t,2>> role_headers;
    for(uint32_t k=0;k<families.size();k++){auto& family=families[k];uint32_t f=first_family+k;
        for(uint32_t lod=0;lod<=family.threshold_count;lod++)for(uint32_t role=0;role<2;role++){uint32_t at=((f*17+lod)*2+role)*2;std::array<uint32_t,2> header{r.role_used+uint32_t(role_words.size()),0};
            for(uint32_t p=family.first_part;p<family.first_part+family.part_count;p++){auto& part=parts[p-first_part];if(part.lod==lod&&(part.flags&(role?1u:2u))){role_words.push_back(p);++header[1];}}
            role_headers.push_back(header);(void)at;}}
    if(uint64_t(r.role_used)+role_words.size()>r.role_capacity||!r.role_parts.mapped||!r.families.mapped||!r.parts.mapped)return false;
    // Commit. Recording reads the batch count, the stock batches and the recording families: none may be in flight.
    plan_cost.reset();{GpuSceneCostScope idle(gpu_scene_costs,GpuSceneCosts::AppendFamiliesIdle);wait_scene_idle();join_opaque_membership();}
    {auto* rows=static_cast<SevkOpaqueFamily*>(r.families.mapped);std::copy(families.begin(),families.end(),rows+first_family);
        check(vmaFlushAllocation(allocator,r.families.memory,first_family*uint64_t(sizeof(SevkOpaqueFamily)),families.size()*uint64_t(sizeof(SevkOpaqueFamily))),"flush appended resident families");}
    {auto* rows=static_cast<SevkOpaquePart*>(r.parts.mapped);std::copy(derived.begin(),derived.end(),rows+first_part);
        check(vmaFlushAllocation(allocator,r.parts.memory,first_part*uint64_t(sizeof(SevkOpaquePart)),derived.size()*uint64_t(sizeof(SevkOpaquePart))),"flush appended resident parts");}
    {auto* words=static_cast<uint32_t*>(r.role_parts.mapped);size_t h=0;
        for(uint32_t k=0;k<families.size();k++)for(uint32_t lod=0;lod<=families[k].threshold_count;lod++)for(uint32_t role=0;role<2;role++){uint32_t at=(((first_family+k)*17+lod)*2+role)*2;words[at]=role_headers[h][0];words[at+1]=role_headers[h][1];++h;}
        std::copy(role_words.begin(),role_words.end(),words+r.role_used);
        check(vmaFlushAllocation(allocator,r.role_parts.memory,0,r.role_parts.bytes),"flush appended resident role lists");r.role_used+=uint32_t(role_words.size());}
    r.family_inputs.insert(r.family_inputs.end(),families.begin(),families.end());++opaque_family_epoch;r.part_inputs.insert(r.part_inputs.end(),parts.begin(),parts.end());
    r.gpu_part_inputs.insert(r.gpu_part_inputs.end(),derived.begin(),derived.end());r.part_count+=uint32_t(parts.size());
    for(auto& slot:r.slots)slot.pending_parts.emplace_back(first_part,uint32_t(parts.size()));
    r.batch_count+=uint32_t(new_batches.size());r.ranges.resize(r.batch_count,OpaqueReferenceState::Range{0,0});
    stock.batches.insert(stock.batches.end(),new_batches.begin(),new_batches.end());stock.geometry.insert(stock.geometry.end(),geometry.begin(),geometry.end());for(auto& g:geometry)stock.geometry_ids.insert(g.id);stock.geometry_validated=false;
    r.recording_families=gpu_opaque::recording_family_batches(r.part_inputs,uint32_t(r.family_inputs.size()));r.run_plan_valid=false;r.stock_main_order={};refresh_opaque_distance_fade();
    note_material_slots(r.material_ids,next_materials);r.material_ids=std::move(next_materials);r.materials_checked=UINT64_MAX;
    auto& upload=resident.upload;for(uint32_t k=0;k<added.size();k++){resident.family_indices.emplace(added[k],first_family+k);upload.source.families.push_back(added[k]);}
    upload.families.insert(upload.families.end(),families.begin(),families.end());upload.parts.insert(upload.parts.end(),parts.begin(),parts.end());upload.part_meshes.insert(upload.part_meshes.end(),meshes.begin(),meshes.end());
    upload.source.batches.insert(upload.source.batches.end(),new_keys.begin(),new_keys.end());for(auto& batch:new_batches)upload.batches.push_back(batch.input);
    if(gpu_retain_families)resident.registry.retain(added);
    resident.appended_families+=added.size();return true;
}
// Rows for instance sources not yet placed: reclaimed rows of the same kind (gpu_source_rows.h) first, then rows past
// source_used. Every planned row is unreferenced: reclaimed rows waited out the queued frames and GPU work that could
// still read them, and rows past source_used lie beyond every published range.
struct GpuSourcePlan {std::vector<std::shared_ptr<const gpu_scene::Source>> sources;std::vector<uint32_t> at;std::vector<bool> reused;std::unordered_map<const gpu_scene::Source*,uint32_t> offsets;uint64_t end{};};
void gpu_scene_plan_source(GpuSourcePlan& plan,const std::shared_ptr<const gpu_scene::Source>& source){
    auto& resident=gpu_resident;if(!source||resident.source_offsets.contains(source)||plan.offsets.contains(source.get()))return;
    uint32_t rows=uint32_t(source->bytes.size()/64),at=gpu_source_reuse?resident.source_rows.take(rows,source->cube):UINT32_MAX;bool reused=at!=UINT32_MAX;
    if(!reused){at=uint32_t(plan.end);plan.end+=rows;}
    plan.sources.push_back(source);plan.at.push_back(at);plan.reused.push_back(reused);plan.offsets.emplace(source.get(),at);
}
// A plan that is not committed hands its reclaimed rows back.
void gpu_scene_abandon_sources(GpuSourcePlan& plan){
    for(size_t k=0;k<plan.sources.size();k++)if(plan.reused[k])gpu_resident.source_rows.give_back(plan.at[k],uint32_t(plan.sources[k]->bytes.size()/64),plan.sources[k]->cube);
    plan.sources.clear();plan.at.clear();plan.reused.clear();plan.offsets.clear();
}
bool gpu_scene_sources_fit(GpuSourcePlan& plan){
    auto& r=opaque_reference;if(plan.end<=r.source_count&&(plan.sources.empty()||r.sources.mapped))return true;
    gpu_scene_count(gpu_scene_costs,GpuSceneCosts::PlaceNoSourceRows);gpu_resident.source_rows_exhausted=plan.end>r.source_count;gpu_scene_abandon_sources(plan);return false;
}
void gpu_scene_write_sources(const GpuSourcePlan& plan){
    auto& resident=gpu_resident;auto& r=opaque_reference;if(plan.sources.empty())return;
    for(size_t k=0;k<plan.sources.size();k++){auto& source=*plan.sources[k];uint64_t at=plan.at[k];
        std::memcpy(static_cast<uint8_t*>(r.sources.mapped)+at*64,source.bytes.data(),source.bytes.size());std::memcpy(r.source_inputs.data()+at*64,source.bytes.data(),source.bytes.size());
        resident.source_offsets.emplace(plan.sources[k],plan.at[k]);
        if(plan.reused[k]){if(!source.bytes.empty())check(vmaFlushAllocation(allocator,r.sources.memory,at*64,source.bytes.size()),"flush reused resident sources");++resident.reused_sources;}}
    if(plan.end>resident.source_used){check(vmaFlushAllocation(allocator,r.sources.memory,uint64_t(resident.source_used)*64,(plan.end-resident.source_used)*64),"flush appended resident sources");resident.source_used=uint32_t(plan.end);}
    ++opaque_source_epoch;resident.appended_sources+=plan.sources.size();
}
// Published slots per placed source. A slot's source changes here only. New references count at once; dropped ones
// settle at the end of the queue call (gpu_scene_settle_sources), after every slot changed in it has counted its new
// source, so a source one actor leaves while another takes it in the same frame is never retired.
void gpu_scene_rebind_source(uint32_t index,const std::shared_ptr<const gpu_scene::Source>& next){
    auto& resident=gpu_resident;auto& previous=resident.upload.source.actors[index].source;if(previous==next)return;
    if(next)++resident.source_refs[next.get()];if(previous)resident.source_unrefs.push_back(previous);
}
// A source no slot references retires its rows, which gpu_scene_plan_source reuses once no queued frame or GPU work
// can read them.
void gpu_scene_settle_sources(){
    auto& resident=gpu_resident;
    for(auto& previous:resident.source_unrefs){auto found=resident.source_refs.find(previous.get());if(found==resident.source_refs.end()||--found->second)continue;
        resident.source_refs.erase(found);auto offset=resident.source_offsets.find(previous);if(offset==resident.source_offsets.end())continue;
        resident.source_rows.retire(offset->second,uint32_t(previous->bytes.size()/64),previous->cube,resident.frames);resident.source_offsets.erase(offset);++resident.retired_sources;}
    resident.source_unrefs.clear();
}
// In-place membership. Removed actors become invisible tombstone slots, added actors take free slots (a slot
// that held the same family first, so reserved capacity is unchanged), and new instance sources append into the
// spare rows of the published source table. Only actor inputs change, through the ordinary per-slot delta path, so
// no table is replaced and the recording in flight is not waited for. Returns false with nothing changed when a
// full publication is needed: an unpublished family, no free slot, no source rows, or a capacity limit.
bool gpu_scene_place_members(const std::vector<gpu_scene::ResidentActor>& changed){
    auto& resident=gpu_resident;auto& r=opaque_reference;
    if(!gpu_resident_deltas||!gpu_in_place||!resident.published||!r.initialized)return false;
    auto& counts=resident.registry.topology_counts();if(counts[0]==resident.topology_counts[0]&&counts[1]==resident.topology_counts[1])return false;
    ++resident.placement_fallbacks; // undone on success
    std::vector<std::pair<uint64_t,uint32_t>> removed;for(auto& [h,i]:resident.actor_indices)if(h&&!resident.registry.contains(h))removed.emplace_back(h,i);
    std::vector<const gpu_scene::ResidentActor*> added;for(auto& a:changed)if(!resident.actor_indices.contains(a.handle))added.push_back(&a);
    if(added.size()>resident.free_slots.size()+removed.size()){gpu_scene_count(gpu_scene_costs,GpuSceneCosts::PlaceNoSlots);return false;}
    for(auto* a:added)if(!resident.family_indices.contains(a->family)){gpu_scene_count(gpu_scene_costs,GpuSceneCosts::PlaceNewFamily);return false;}
    GpuSourcePlan plan;plan.end=resident.source_used;for(auto* a:added)gpu_scene_plan_source(plan,a->source);
    if(!gpu_scene_sources_fit(plan))return false;
    // Slots: a free slot that held the same family first, then any.
    std::unordered_map<uint32_t,std::vector<uint32_t>> pool;for(uint32_t i:resident.free_slots)pool[r.actors[i].family].push_back(i);for(auto& [h,i]:removed)pool[r.actors[i].family].push_back(i);
    std::vector<uint32_t> slots(added.size(),UINT32_MAX);
    for(size_t k=0;k<added.size();k++){auto found=pool.find(resident.family_indices.at(added[k]->family));if(found!=pool.end()&&!found->second.empty()){slots[k]=found->second.back();found->second.pop_back();}}
    for(size_t k=0;k<added.size();k++)if(slots[k]==UINT32_MAX)for(auto& [family,list]:pool)if(!list.empty()){slots[k]=list.back();list.pop_back();break;}
    auto tombstone=[&](const SevkOpaqueActor& from){auto t=from;t.flags&=~(1u|8u|16u);t.owner=gpu_tombstone_owner;t.hidden_views[0]=t.hidden_views[1]=0;t.depth_revision=from.depth_revision+1;return t;};
    auto prospective=r.actors;for(auto& [h,i]:removed)prospective[i]=tombstone(r.actors[i]);
    for(size_t k=0;k<added.size();k++){auto& a=*added[k];auto input=a.input.input;input.family=resident.family_indices.at(a.family);
        input.source_first=a.source?(resident.source_offsets.contains(a.source)?resident.source_offsets.at(a.source):plan.offsets.at(a.source.get()))+a.input.source_first:0;input.source_count=a.input.source_count;prospective[slots[k]]=input;}
    try{validate_opaque_reference_capacity(prospective);}catch(const std::runtime_error& e){
        bool ranges=std::strstr(e.what(),"batch capacity")!=nullptr;bool recut=false;
        if(ranges&&gpu_range_repartition&&gpu_scene_repartition_ranges(prospective)){try{validate_opaque_reference_capacity(prospective);recut=true;}catch(const std::runtime_error&){}}
        if(!recut){gpu_scene_count(gpu_scene_costs,ranges?GpuSceneCosts::PlaceRanges:GpuSceneCosts::PlaceCapacity);gpu_scene_abandon_sources(plan);return false;}}
    --resident.placement_fallbacks;
    // Commit. Planned source rows are unreferenced (gpu_scene_plan_source), so frames in flight never read them.
    gpu_scene_write_sources(plan);
    if(!removed.empty()){std::vector<uint32_t> ids;std::vector<SevkOpaqueActor> tombs;std::vector<SevkOpaqueAppearanceUpdate> empty;
        for(auto& [h,i]:removed){auto t=prospective[i];t.generation=resident.registry.reserve_generation();ids.push_back(i);tombs.push_back(t);empty.push_back({i,0,0,0});
            gpu_scene_rebind_root(i,gpu_scene::ResidentActor{});gpu_scene_rebind_source(i,nullptr);resident.upload.source.actors[i]={};resident.upload.actors[i]=t;resident.upload.handles[i]=0;resident.actor_indices.erase(h);}
        update_opaque_reference_actors(ids.data(),tombs.data(),uint32_t(ids.size()),nullptr,0,true,true);update_opaque_reference_appearances(empty.data(),uint32_t(empty.size()),nullptr,0);resident.tombstoned+=removed.size();}
    // Added actors take their slots here; the delta path that follows commits their inputs, objects and appearances.
    for(size_t k=0;k<added.size();k++){resident.actor_indices[added[k]->handle]=slots[k];resident.upload.handles[slots[k]]=added[k]->handle;}
    resident.free_slots.clear();for(auto& [family,list]:pool)resident.free_slots.insert(resident.free_slots.end(),list.begin(),list.end());
    resident.topology_counts[0]=counts[0];resident.topology_counts[1]=counts[1];resident.placed+=added.size();return true;
}
// New instance sources of published actors take reclaimed or spare source rows, as gpu_scene_place_members does for
// added actors. A damaged grid cell rebuilds its instance buffer as a new source: a rocket volley changed about 80,
// and each one republished the whole topology (about 130 ms on the build thread). False, with nothing placed, when
// the rows do not fit.
bool gpu_scene_append_sources(const std::vector<gpu_scene::ResidentActor>& changed){
    auto& resident=gpu_resident;GpuSourcePlan plan;plan.end=resident.source_used;
    for(auto& actor:changed)gpu_scene_plan_source(plan,actor.source);
    if(plan.sources.empty())return true;
    if(!gpu_resident_deltas||!gpu_in_place){gpu_scene_abandon_sources(plan);gpu_scene_count(gpu_scene_costs,GpuSceneCosts::PlaceNoSourceRows);return false;}
    if(!gpu_scene_sources_fit(plan))return false;
    gpu_scene_write_sources(plan);return true;
}
bool gpu_scene_can_rebind(const std::vector<gpu_scene::ResidentActor>& changed){
    auto& resident=gpu_resident;auto& counts=resident.registry.topology_counts();
    if(counts[0]!=resident.topology_counts[0]||counts[1]!=resident.topology_counts[1])return false;
    for(auto& actor:changed)if(!resident.actor_indices.contains(actor.handle))return false;
    if(!gpu_scene_append_sources(changed))return false;
    return gpu_scene_patch_bindings(changed);
}
void gpu_scene_rebind_root(uint32_t index,const gpu_scene::ResidentActor& actor){
    auto& resident=gpu_resident;auto old=resident.upload.source.actors[index].input.group,next=actor.input.group;if(old==next)return;
    if(old){auto found=resident.group_actors.find(old);if(found!=resident.group_actors.end()){auto& members=found->second;members.erase(std::remove(members.begin(),members.end(),index),members.end());
        if(members.empty()){resident.group_actors.erase(found);std::erase_if(resident.queries,[&](auto& q){return q.group==old;});}
        else for(auto& q:resident.queries)if(q.group==old)q.representative=opaque_reference.actors[members.front()].owner;}}
    if(next){auto& members=resident.group_actors[next];if(members.empty())resident.queries.push_back({next,0,actor.input.input.owner,0});members.push_back(index);}
}
void queue_gpu_scene_frame(const SevkOpaqueFrame& frame,const SevkOpaqueView* views,uint32_t count){
    critical_profile::Scope profile(critical_profile::PassPrepare,true);GpuSceneCostScope body(gpu_scene_costs,GpuSceneCosts::QueueBody);
    auto& resident=gpu_resident;++resident.frames;if(!resident.published)throw std::runtime_error("resident topology has not been published");
    // Retired source rows wait four queued frames (past the queue/latch pipeline), then the newest submission (next
    // completion included, for a frame being recorded) before they are reused.
    resident.source_rows.advance(resident.frames,next_completion+1,stats.completed_timeline,4);
    // Two build stages: stage A(N+1) can queue before stage B(N) has latched frame N in begin_frame; wait for it.
    if(build_stages&&scene_lock&&opaque_reference.next_ready){auto at=std::chrono::steady_clock::now();gpu_scene_wait("latch",[&]{return !opaque_reference.next_ready;});
        ++latch_waits;latch_wait_us+=uint64_t(std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-at).count());}
    // Visible-based sizing: a completed frame passed three quarters of the reference tables (or overflowed them); grow
    // them now, before the scene needs more. Rare: capacity at least doubles the observed peak each time.
    if(opaque_reference_wants_growth()){publish_gpu_scene(opaque_reference.view_capacity,0,0);++opaque_reference_growths;
        std::fprintf(stderr,"GPU-scene references grew to %u of %llu worst case (peak %llu)\n",opaque_reference.reference_capacity,(unsigned long long)opaque_reference.reference_worst,(unsigned long long)opaque_reference_peak.load());std::fflush(stderr);}
    // Meshes held for the published topology alone (hold_listed_mesh) wait for a publication that happens anyway; past
    // this much, one is made to free them. SE_VULKAN_GPU_OPAQUE_HELD_MESH_MB sets the amount.
    static const uint64_t held_limit=[]{const char* v=std::getenv("SE_VULKAN_GPU_OPAQUE_HELD_MESH_MB");return (v?std::strtoull(v,nullptr,10):256ull)<<20;}();
    if(opaque_stock.held_bytes>opaque_stock.held_floor+held_limit){
        // Optional work: a capacity refusal leaves the live publication as it was, so keep the meshes and go on.
        try{publish_gpu_scene(opaque_reference.view_capacity,0,0);}catch(const gpu_opaque::CapacityError&){opaque_stock.held_floor=opaque_stock.held_bytes;}}
    // Rebinding and publication replace tables the in-flight recording reads (materials, parts, buffers): rare, so
    // they wait for it to end.
    // In-place membership changes only actor inputs and needs neither. A binding patch or a family/source/group
    // topology change of a published actor still takes the original path.
    // With the topology unchanged (moving grids: a few hundred recomposed child poses a frame) the loop reads the
    // registry's records in place; copying each one (about 0.25 us with its appearances) cost about 80 us on Pertam.
    // A topology change takes whole copies: the paths below re-resolve or republish from them.
    decltype(gpu_resident.registry.changed(0)) copies;std::vector<const gpu_scene::ResidentActor*> changed;
    {GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::QueueChanged);if(resident.topology==resident.registry.topology())changed=resident.registry.changed_refs(resident.revision);else copies=resident.registry.changed(resident.revision);}
    if(resident.topology!=resident.registry.topology())gpu_scene_append_families(copies);
    bool placed=resident.topology!=resident.registry.topology()&&gpu_scene_place_members(copies);
    // Only a family rebinding replaces tables the recording in flight reads. Source and group changes of published
    // actors, and in-place placement, change actor inputs and appended rows only, so they need no idle wait (a
    // refused placement still republishes below, which waits itself).
    bool patch=false;for(auto& actor:copies)if(!resident.family_indices.contains(actor.family)){patch=true;break;}
    if(resident.topology!=resident.registry.topology()&&patch)wait_scene_idle();
    if(resident.topology!=resident.registry.topology()&&(!gpu_resident_deltas||!gpu_scene_can_rebind(copies))){publish_gpu_scene(opaque_reference.view_capacity,0,0);copies=resident.registry.changed(resident.revision);}
    if(!copies.empty()){changed.reserve(copies.size());for(auto& actor:copies)changed.push_back(&actor);}
    if(gpu_scene_costs.enabled)gpu_scene_costs.values[GpuSceneCosts::QueueChangedActors*2]+=changed.size();
    if(!changed.empty()){GpuSceneCostScope apply(gpu_scene_costs,GpuSceneCosts::QueueApply);
        std::unordered_map<uint64_t,uint32_t> indices;{GpuSceneCostScope cost(gpu_scene_costs,GpuSceneCosts::DeltaIndices);if(!gpu_resident_deltas)for(uint32_t i=0;i<resident.upload.handles.size();i++)indices.emplace(resident.upload.handles[i],i);}
        std::vector<uint32_t> ids;std::vector<SevkOpaqueActor> actors;std::vector<uint8_t> objects;std::vector<SevkOpaqueAppearance> appearances;std::vector<SevkOpaqueAppearanceUpdate> appearance_updates;
        ids.reserve(changed.size());actors.reserve(changed.size());objects.reserve(changed.size()*128);
        for(const auto* entry:changed){const auto& actor=*entry;uint32_t index=gpu_resident_deltas?resident.actor_indices.at(actor.handle):indices.at(actor.handle);auto input=actor.input.input;
            input.family=gpu_resident_deltas?resident.family_indices.at(actor.family):resident.upload.actors[index].family;
            input.source_first=gpu_resident_deltas?(actor.source?resident.source_offsets.at(actor.source)+actor.input.source_first:0):resident.upload.actors[index].source_first- resident.upload.source.actors[index].input.source_first+actor.input.source_first;
            input.source_count=actor.input.source_count;ids.push_back(index);actors.push_back(input);objects.insert(objects.end(),actor.input.object.begin(),actor.input.object.end());if(actor.appearance_revision>resident.revision)appearance_updates.push_back({index,uint32_t(appearances.size()),uint32_t(actor.input.appearances.size()),0});
            actors.back().depth_revision=uint32_t(actor.revision);actors.back().hidden_views[0]=opaque_reference.actors[index].hidden_views[0];actors.back().hidden_views[1]=opaque_reference.actors[index].hidden_views[1];if(actor.appearance_revision>resident.revision)for(auto& a:actor.input.appearances){SevkOpaqueAppearance entry{a.material,a.visible,{uint32_t(a.colour[0])|(uint32_t(a.colour[1])<<16),uint32_t(a.colour[2])|(uint32_t(a.colour[3])<<16)},{}};std::copy(a.old_colour.begin(),a.old_colour.end(),entry.old_colour);appearances.push_back(entry);}}
        update_opaque_reference_actors(ids.data(),actors.data(),uint32_t(ids.size()),objects.data(),uint32_t(objects.size()),gpu_resident_deltas);update_opaque_reference_appearances(appearance_updates.data(),uint32_t(appearance_updates.size()),appearances.data(),uint32_t(appearances.size()));
        if(gpu_resident_deltas)for(uint32_t i=0;i<changed.size();i++){gpu_scene_rebind_root(ids[i],*changed[i]);gpu_scene_rebind_source(ids[i],changed[i]->source);resident.upload.source.actors[ids[i]]=*changed[i];resident.upload.actors[ids[i]]=actors[i];}
        resident.topology=resident.registry.topology();resident.topology_counts=resident.registry.topology_counts();resident.revision=resident.registry.revision();resident.registry.acknowledge(resident.revision);
    }gpu_scene_settle_sources();resident.next_view_map.fill(UINT32_MAX);for(uint32_t i=0;i<count;i++){if(views[i].id>=64||resident.next_view_map[views[i].id]!=UINT32_MAX)throw std::runtime_error("duplicate resident view identity");resident.next_view_map[views[i].id]=i;}queue_opaque_reference_frame(frame,views,count);
}
void gpu_scene_queries(const SevkOpaqueView* views,uint32_t count,SevkPassQuery* queries,uint32_t capacity,uint32_t& total){
    auto& resident=gpu_resident;if(own_frame_open()||!resident.published||!views||!count||count>opaque_reference.view_capacity)throw std::runtime_error("invalid resident root-query frame");uint64_t mask=0;for(uint32_t v=0;v<count;v++)if((views[v].flags&1)&&views[v].id<9)mask|=uint64_t(1)<<views[v].id;
    std::vector<SevkPassQuery> needed;for(auto& q:resident.queries){bool visible=false;for(uint32_t index:resident.group_actors.at(q.group))visible|=(opaque_reference.actors[index].flags&1)!=0;if(visible){auto entry=q;entry.views=mask;needed.push_back(entry);}}
    total=uint32_t(needed.size());if(queries){if(capacity<total)throw std::runtime_error("resident query capacity");std::copy(needed.begin(),needed.end(),queries);}

}
void gpu_scene_visibility(const SevkPassQueryResult* results,uint32_t count){
    auto& resident=gpu_resident;if(own_frame_open()||!resident.published||(!results&&count))throw std::runtime_error("invalid resident root visibility");std::unordered_map<uint64_t,uint64_t> hidden;for(uint32_t i=0;i<count;i++)hidden[results[i].group]=results[i].hidden_views;
    for(auto& [group,members]:resident.group_actors){uint64_t mask=hidden[group],packed=0;for(uint32_t id=0;id<64;id++)if((mask&(uint64_t(1)<<id))&&resident.next_view_map[id]<opaque_reference.next_view_count)packed|=uint64_t(1)<<resident.next_view_map[id];for(uint32_t index:members){auto& a=opaque_reference.actors[index];if(a.hidden_views[0]!=uint32_t(packed)||a.hidden_views[1]!=uint32_t(packed>>32)){a.hidden_views[0]=uint32_t(packed);a.hidden_views[1]=uint32_t(packed>>32);opaque_reference.versions[index]=++opaque_reference.revision;}}}
}
void gpu_scene_selector(uint64_t handle,SevkOpaqueSelector& selector){
    if(recording)throw std::runtime_error("selector handoff during recording");auto& resident=gpu_resident;selector=resident.registry.actor(handle).input.selector;
    if(resident.published){auto found=resident.actor_indices.find(handle);if(found!=resident.actor_indices.end()){wait(next_completion);check(vmaInvalidateAllocation(allocator,opaque_reference.selectors.memory,0,opaque_reference.selectors.bytes),"completed resident selector handoff");selector=static_cast<const SevkOpaqueSelector*>(opaque_reference.selectors.mapped)[found->second];resident.registry.selector_handoff(handle,selector);}}
}
