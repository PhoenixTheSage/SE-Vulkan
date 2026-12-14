// Resident voxel cells (se_voxel_cells.h): committed parts per cell, a frame's cell records, and their emission after
// the queued world, next to the OLD cells and on the same (async) emission job.
void voxel_set_layout(uint32_t layout,const SevkVoxelLayout& value){
    if(layout>1||value.size==0||value.size>4096||value.bytes!=value.size)throw std::runtime_error("invalid voxel object layout");
    auto field=[&](uint32_t at,uint32_t floats){if(at%4||uint64_t(at)+floats*4>value.size)throw std::runtime_error("voxel object field outside its block");};
    field(value.lod,1);field(value.offset,3);field(value.scale,3);field(value.radius,1);field(value.start,1);field(value.center,3);
    field(value.row0,4);field(value.row1,4);field(value.row2,4);field(value.color,3);field(value.emissive,1);field(value.alpha,2);
    settle_cells();voxels.layouts[layout]=value;voxels.layout_ready[layout]=true;
}
void voxel_cells_queue(const SevkVoxelCommit* commits,uint32_t commit_count,const SevkVoxelPart* parts,uint32_t part_count,const SevkVoxelRecord* records,uint32_t record_count){
    if(frame_open()||commit_count>1000000||part_count>4000000||record_count>1000000||(commit_count&&!commits)||(part_count&&!parts)||(record_count&&!records))throw std::runtime_error("invalid voxel cell queue");
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];if(!c.handle||uint64_t(c.part_offset)+c.part_count>part_count)throw std::runtime_error("invalid voxel cell commit");
        for(uint32_t p=0;p<c.part_count;p++){const auto& part=parts[c.part_offset+p];if(!part.recipe||part.layout>1||part.reserved||!voxels.layout_ready[part.layout])throw std::runtime_error("invalid voxel cell part");}}
    for(uint32_t i=0;i<record_count;i++){const auto& r=records[i];if(!r.handle||r.reserved||r.cascades>255)throw std::runtime_error("invalid voxel cell record");
        for(float v:r.rows)if(!std::isfinite(v))throw std::runtime_error("nonfinite voxel cell record");
        for(float v:{r.offset[0],r.offset[1],r.offset[2],r.lod,r.scale,r.dither,r.spherize_radius,r.spherize_start,r.spherize_center[0],r.spherize_center[1],r.spherize_center[2],r.origin[0],r.origin[1],r.origin[2],r.radius})
            if(!std::isfinite(v))throw std::runtime_error("nonfinite voxel cell record");}
    // The previous frame's emission reads the cell table: join it before changing the table.
    settle_cells();
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];
        if(!c.part_count){if(auto it=voxels.cells.find(c.handle);it!=voxels.cells.end()){voxels.parts-=uint32_t(it->second.size());voxels.cells.erase(it);}continue;}
        auto& cell=voxels.cells[c.handle];voxels.parts-=uint32_t(cell.size());cell.assign(parts+c.part_offset,parts+c.part_offset+c.part_count);voxels.parts+=c.part_count;}
    voxels.records.assign(records,records+record_count);voxels.pending=record_count!=0;
}
// Defined parts (Stage B registration): each part keeps the recipe its cell had at the same position when that recipe
// is live and matches the definition; the rest register here, all validated before any is published. A released
// recording may be running: registration only fills a new or retired slot and adds dependency rows, under
// recipe_mutex, which the recorder's revalidation also takes. The emission job was joined by the scene call.
void voxel_cells_queue_defined(const SevkVoxelCommit* commits,uint32_t commit_count,const SevkVoxelDefinedPart* defined,uint32_t part_count,const SevkVoxelRecord* records,uint32_t record_count){
    if(frame_open()||commit_count>1000000||part_count>4000000||(commit_count&&!commits)||(part_count&&!defined))throw std::runtime_error("invalid voxel cell queue");
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];if(!c.handle||uint64_t(c.part_offset)+c.part_count>part_count)throw std::runtime_error("invalid voxel cell commit");
        for(uint32_t p=0;p<c.part_count;p++){const auto& d=defined[c.part_offset+p];if(d.layout>1||d.reserved||!voxels.layout_ready[d.layout])throw std::runtime_error("invalid voxel cell part");}}
    settle_cells();
    using clock=std::chrono::steady_clock;auto ns=[](clock::time_point a,clock::time_point b){return uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(b-a).count());};
    // A deferred mesh batch (sevk_apply_voxel_meshes_deferred) may still wait behind the released recording: let the
    // recording end, which applies the queued calls in order, before registering recipes on its meshes.
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];bool missing=false;
        for(uint32_t p=0;p<c.part_count&&!missing;p++)missing=!world.meshes.count(defined[c.part_offset+p].mesh);
        if(missing){auto at=clock::now();wait_for_recording_end();++voxels.stats.mesh_waits;voxels.stats.mesh_wait_ns+=ns(at,clock::now());break;}}
    auto& out=voxels.resolved;out.assign(part_count,SevkVoxelPart{});
    auto source=[](const SevkVoxelDefinedPart& d){SevkWorldRecipe s{};s.size=sizeof(s);s.pipeline=d.pipeline;s.object_bytes=d.object_bytes;s.mesh=d.mesh;s.color=d.color;s.normal=d.normal;s.extensions=d.extensions;s.alpha=d.alpha;return s;};
    std::unique_lock<std::mutex> guard(recipe_mutex,std::defer_lock);if(overlap_from_caller())guard.lock();
    auto t0=clock::now();std::vector<uint32_t> missing;std::vector<WorldRecipe> made;uint64_t reused=0;
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];if(!c.part_count)continue;
        auto old=voxels.cells.find(c.handle);
        for(uint32_t p=0;p<c.part_count;p++){uint32_t at=c.part_offset+p;const auto& d=defined[at];out[at].layout=d.layout;
            if(old!=voxels.cells.end()&&p<old->second.size()){uint64_t h=old->second[p].recipe;uint32_t index=uint32_t(h)-1,generation=uint32_t(h>>32);
                if(index<world.recipes.size()){const auto& r=world.recipes[index];const auto& k=r.packet;
                    if(r.alive&&r.generation==generation&&k.pipeline==d.pipeline&&k.object_bytes==d.object_bytes&&k.mesh==d.mesh&&k.color==d.color&&k.normal==d.normal&&k.extensions==d.extensions&&k.alpha==d.alpha){out[at].recipe=h;++reused;continue;}}}
            missing.push_back(at);made.push_back(make_world_recipe(source(d),true));}}
    auto t1=clock::now();
    for(size_t k=0;k<missing.size();++k)out[missing[k]].recipe=publish_world_recipe(std::move(made[k]));
    auto t2=clock::now();if(guard.owns_lock())guard.unlock();
    auto& s=voxels.stats;s.recipes_reused+=reused;if(!missing.empty()){++s.recipe_batches;s.recipe_count+=missing.size();s.recipe_ns+=ns(t0,t2);s.recipe_validate_ns+=ns(t0,t1);}
    voxel_cells_queue(commits,commit_count,out.data(),part_count,records,record_count);
}
// Writes the frame's voxel draws into out after its other draws. Runs where emit_cells_into runs (recording thread or
// the async emission job). A part whose recipe retired since its commit (its mesh was removed while this frame was
// in flight) is skipped; managed code recommits the cell.
void emit_voxels_into(WorldSubmission& out){
    voxels.stats.cells=uint32_t(voxels.cells.size());voxels.stats.parts=voxels.parts;
    if(!voxels.pending)return;voxels.pending=false;
    auto& items=voxels.items;items.clear();
    uint64_t object_start=out.draw_objects.size(),cursor=object_start;uint32_t stale=0;
    for(const auto& r:voxels.records){
        auto found=voxels.cells.find(r.handle);if(found==voxels.cells.end()){++stale;continue;}
        for(const auto& part:found->second){
            uint32_t index=uint32_t(part.recipe)-1,generation=uint32_t(part.recipe>>32);
            if(index>=world.recipes.size()||index>=world.recipe_brief.size()){++stale;continue;}
            const auto* brief=&world.recipe_brief[index];if(!brief->alive||brief->generation!=generation){++stale;continue;}
            auto& recipe=world.recipes[index];if(!brief->valid){validate_world_recipe(recipe);brief=&world.recipe_brief[index];}
            const auto& packet=recipe.packet;const auto& layout=voxels.layouts[part.layout];
            if(brief->instanced||packet.object_bytes!=layout.size)throw std::runtime_error("voxel cell recipe contract mismatch");
            if(out.draws.size()>=65536)throw std::runtime_error("voxel cell draws exceed the queued frame budget");
            WorldDraw own{};own.packet=packet;own.packet.instance_count=1;own.packet.flags=r.flags;own.packet.reserved=r.cascades;std::memcpy(own.packet.origin,r.origin,12);own.packet.radius=r.radius;
            own.recipe=&recipe;own.recipe_generation=generation;own.geometry=recipe.geometry;
            own.object_at=uint32_t(cursor);own.object_n=packet.object_bytes;items.push_back({&r,part.layout,uint32_t(cursor)});cursor+=world_align(packet.object_bytes);
            if(cursor>256ull*1024*1024)throw std::runtime_error("voxel cell frame exceeds bounded upload budget");
            out.draws.push_back(own);
        }
    }
    out.draw_objects.resize(size_t(cursor));uint8_t* objects=out.draw_objects.data();
    auto write=[&](uint32_t k){const auto& item=items[k];const auto& r=*item.record;const auto& l=voxels.layouts[item.layout];uint8_t* o=objects+item.object_at;
        std::memset(o,0,l.size);auto put=[&](uint32_t at,std::initializer_list<float> values){std::memcpy(o+at,values.begin(),values.size()*4);};
        put(l.lod,{r.lod});put(l.offset,{r.offset[0],r.offset[1],r.offset[2]});put(l.scale,{r.scale,r.scale,r.scale});
        put(l.radius,{r.spherize_radius});put(l.start,{r.spherize_start});put(l.center,{r.spherize_center[0],r.spherize_center[1],r.spherize_center[2]});
        std::memcpy(o+l.row0,r.rows,16);std::memcpy(o+l.row1,r.rows+4,16);std::memcpy(o+l.row2,r.rows+8,16);
        put(l.color,{1,1,1});put(l.emissive,{1});put(l.alpha,{r.dither,0});};
    uint32_t n=uint32_t(items.size());
    if(n>=512)sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,n,write);else for(uint32_t k=0;k<n;++k)write(k);
    out.validation_stats.draws+=n;out.queue_work.draws+=n;out.recipe_stats.draws+=n;out.recipe_stats.geometry_reused+=n;cells_emit_uncounted+=n;
    voxels.stats.records=uint32_t(voxels.records.size());voxels.stats.draws=n;voxels.stats.stale=stale;voxels.stats.object_bytes=cursor-object_start;
    ++voxels.stats.frames;voxels.stats.draws_total+=n;voxels.stats.stale_total+=stale;
}
