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
    // Recipes a defined commit registered for a cell that the cell no longer uses (a removed cell, or a part whose
    // definition changed: a new voxel material id after a Graphics change or atlas eviction) retire here. Only mesh
    // removal retired them before, so a recommit with a live mesh left the old recipe holding its slot, and repeated
    // material rebuilds filled the 65536-slot table. Removals arrive here without defined parts, so this is the one place.
    if(auto orphans=orphaned_cell_recipes(commits,commit_count,parts);!orphans.empty()){
        // A released recording may still read these recipes. Scene calls hold api_mutex, which guards record_running:
        // while it runs, queue the retirement as a deferred call (applied in order once the recording ends, after a
        // deferred mesh batch that may retire some of them first). Retirement is idempotent per handle generation.
        if(overlap_from_caller()&&record_running){std::lock_guard q(deferred_mutex);
            deferred.push_back({[orphans=std::move(orphans)](Renderer& r){for(uint64_t h:orphans)r.retire_cell_recipe(h);return 0;},false});}
        else for(uint64_t h:orphans)retire_cell_recipe(h); // counted in SevkRecipeStats.retired
    }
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
    for(size_t k=0;k<missing.size();++k){made[k].cell_owned=true;out[missing[k]].recipe=publish_world_recipe(std::move(made[k]));}
    auto t2=clock::now();if(guard.owns_lock())guard.unlock();
    auto& s=voxels.stats;s.recipes_reused+=reused;if(!missing.empty()){++s.recipe_batches;s.recipe_count+=missing.size();s.recipe_ns+=ns(t0,t2);s.recipe_validate_ns+=ns(t0,t1);}
    voxel_cells_queue(commits,commit_count,out.data(),part_count,records,record_count);
}
// Live cell-owned recipes of the committed cells' previous parts that the new parts do not keep. Runs before
// voxel_cells_queue replaces the cells. A removal (no parts) orphans all of its cell's recipes.
std::vector<uint64_t> orphaned_cell_recipes(const SevkVoxelCommit* commits,uint32_t commit_count,const SevkVoxelPart* resolved){
    std::vector<uint64_t> orphans;
    for(uint32_t i=0;i<commit_count;i++){const auto& c=commits[i];auto old=voxels.cells.find(c.handle);if(old==voxels.cells.end())continue;
        for(const auto& part:old->second){uint64_t h=part.recipe;uint32_t index=uint32_t(h)-1,generation=uint32_t(h>>32);
            if(!h||index>=world.recipes.size())continue;const auto& r=world.recipes[index];if(!r.alive||!r.cell_owned||r.generation!=generation)continue;
            bool kept=false;for(uint32_t p=0;p<c.part_count&&!kept;p++)kept=resolved[c.part_offset+p].recipe==h;
            if(!kept&&std::find(orphans.begin(),orphans.end(),h)==orphans.end())orphans.push_back(h);}}
    return orphans;
}
// Retires one recipe the way mesh removal does (invalidate_world_recipes with retire): its slot returns to the free
// list and its generation no longer matches, so a stale handle is skipped by the cell emission.
void retire_cell_recipe(uint64_t h){
    uint32_t index=uint32_t(h)-1,generation=uint32_t(h>>32);if(!h||index>=world.recipes.size())return;
    auto& r=world.recipes[index];if(!r.alive||r.generation!=generation)return;
    r.valid=false;r.alive=false;r.cell_owned=false;r.material_epochs={};brief_recipe(r);remove_recipe_dependencies(r);
    world.free_recipes.push_back(index);--world.recipe_live;++world.recipe_retired;
}
// Writes the frame's voxel draws into out after its other draws. Runs where emit_cells_into runs (recording thread or
// the async emission job). A part whose recipe retired since its commit (its mesh was removed while this frame was
// in flight) is skipped; managed code recommits the cell.
// Voxel draw-index grouping (SE_VULKAN_VOXEL_INDEXED=1): cells arrive near to far, each with about 12 parts of
// different materials, so consecutive draws rarely share a material set. Within each window of
// SE_VULKAN_VOXEL_INDEXED_WINDOW records (default 0: submission order; at 1500 m/s grouping cost the emission job
// about 240 us a frame, more than recording saved) parts are grouped stably by
// (pipeline, dither state, material, geometry page): windows stay near to far for early depth, and a group becomes one
// indirect run. Only the order inside a window changes; every draw, its constants and its object block are unchanged.
struct VoxelRunKey{uint32_t pipeline{};bool undithered{};uint64_t color{},alpha{};VkBuffer vertices{},indices{};bool operator==(const VoxelRunKey&)const=default;};
VoxelRunKey voxel_run_key(const WorldRecipe& recipe,bool undithered){
    return {recipe.packet.pipeline,undithered,recipe.packet.color,recipe.packet.alpha,recipe.geometry?recipe.geometry->vertices.handle:VK_NULL_HANDLE,recipe.geometry?recipe.geometry->indices.handle:VK_NULL_HANDLE};}
void voxel_group_windows(std::vector<VoxelState::Item>& items){
    static const uint32_t window=[]{const char* v=std::getenv("SE_VULKAN_VOXEL_INDEXED_WINDOW");return v?uint32_t(std::strtoul(v,nullptr,10)):0u;}();
    if(!window||items.size()<2)return;
    static thread_local std::vector<VoxelState::Item> grouped;static thread_local std::vector<VoxelRunKey> keys,distinct;static thread_local std::vector<uint32_t> group_of,counts;
    grouped.resize(items.size());keys.resize(items.size());group_of.resize(items.size());
    for(size_t k=0;k<items.size();++k)keys[k]=voxel_run_key(world.recipes[items[k].recipe],items[k].record->dither<=0.f);
    for(size_t begin=0;begin<items.size();){
        // A window ends after `window` distinct records (items of one record are consecutive).
        size_t end=begin;uint32_t records=0;const SevkVoxelRecord* last=nullptr;
        while(end<items.size()){if(items[end].record!=last){if(records==window)break;last=items[end].record;++records;}++end;}
        distinct.clear();counts.clear();
        for(size_t k=begin;k<end;++k){uint32_t g=0;while(g<distinct.size()&&!(distinct[g]==keys[k]))++g;if(g==distinct.size()){distinct.push_back(keys[k]);counts.push_back(0);}group_of[k]=g;++counts[g];}
        uint32_t at=uint32_t(begin);for(auto& c:counts){uint32_t n=c;c=at;at+=n;}
        for(size_t k=begin;k<end;++k)grouped[counts[group_of[k]]++]=items[k];
        begin=end;}
    items.swap(grouped);
}
// Indirect command for one voxel draw, written by the parallel fill: a main G-buffer draw gets a real command
// (firstInstance = object byte offset / 16; mesh offsets inside its bound-at-0 buffers); a draw outside the main G-buffer
// gets instanceCount 0, so a run may span it; a main draw that cannot be indexed is a barrier. Returns that kind (0 not
// main, 1 real, 2 barrier).
uint32_t voxel_command(const WorldDraw& d,WorldIndirectPlan::Command& command){
    const auto& mesh=*d.geometry;command={};if(d.packet.flags&(4096|8192))return 0;
    if(!(mesh.vertex_stride&&mesh.vertex_offset%mesh.vertex_stride==0&&mesh.index_offset%4==0&&d.object_at%16==0))return 2;
    command={mesh.index_count,1u,uint32_t(mesh.index_offset/4),int32_t(mesh.vertex_offset/mesh.vertex_stride),d.object_at/16};return 1;
}
bool voxel_same_run(const WorldDraw& a,const WorldDraw& b){
    return a.packet.pipeline==b.packet.pipeline&&a.undithered==b.undithered&&a.packet.color==b.packet.color&&a.packet.alpha==b.packet.alpha&&
        a.geometry->vertices.handle==b.geometry->vertices.handle&&a.geometry->indices.handle==b.geometry->indices.handle;}
// Run extents, backward over the kinds the fill left in voxel_run_end: a run covers consecutive real draws of one key
// with only zero commands between them; recording also requires the same material set.
void voxel_build_runs(WorldSubmission& out,size_t first,uint32_t n){
    auto& ends=out.voxel_run_end;const WorldDraw* draws=out.draws.data()+first;uint32_t next_real=UINT32_MAX;
    for(uint32_t k=n;k-->0;){uint32_t kind=ends[k];
        if(kind==2){ends[k]=UINT32_MAX;next_real=UINT32_MAX;continue;}
        if(kind==0){ends[k]=UINT32_MAX;continue;}
        ends[k]=next_real!=UINT32_MAX&&voxel_same_run(draws[next_real],draws[k])?ends[next_real]:k;next_real=k;}
}
// Resident voxel main view (default; SE_VULKAN_VOXEL_BINDLESS=0 turns it off): whether this frame's emission may move main-view cells to the
// resident buckets. Their recording needs both bindless twins. Velocity pipelines elsewhere (grids, characters) are
// fine: the stock twins write three targets and dynamicRenderingUnusedAttachments lets them draw in the velocity
// pass, as the stock voxel pipelines do (voxel motion stays the cleared/camera-only value, as on DX11 without a voxel
// owner). record_voxel_resident falls back on a mismatched pass.
bool voxel_resident_allowed()const{
    if(!world.voxel_resident_requested||!world.voxel_indexed_layout||world.voxel_bindless_slots.empty()||world.pipelines.size()<22)return false;
    // A pack's velocity voxel owner keeps the path when its velocity twin was built (VoxelResidentVelocity-1).
    for(uint32_t id:{20u,21u}){const auto& p=world.pipelines[id];if(!p.handle||!p.indexed||(p.velocity&&!world.voxel_velocity_layout))return false;}
    return true;
}
// Resident voxel cascades (default with the resident main view; SE_VULKAN_VOXEL_SHADOW_RESIDENT=0 off): both shadow
// pipelines carry their draw-index twin. record_voxel_shadow_resident falls back per draw when a twin went missing.
bool voxel_shadow_allowed()const{
    if(!world.voxel_shadow_requested||!world.voxel_indexed_layout||world.voxel_bindless_slots.empty()||world.pipelines.size()<54)return false;
    for(uint32_t id:{52u,53u}){const auto& p=world.pipelines[id];if(!p.handle||!p.indexed||p.velocity)return false;}
    return true;
}
void emit_voxels_into(WorldSubmission& out){
    voxels.stats.cells=uint32_t(voxels.cells.size());voxels.stats.parts=voxels.parts;
    out.voxel_commands.clear();out.voxel_run_end.clear();out.voxel_first=0;
    out.voxel_resident_commands.clear();out.voxel_resident_buckets.clear();out.voxel_resident_draws.clear();out.voxel_resident_set_draw=UINT32_MAX;
    out.voxel_shadow_commands.clear();out.voxel_shadow_buckets.clear();out.voxel_shadow_draws.clear();out.voxel_shadow_set_draw=UINT32_MAX;
    if(!voxels.pending)return;voxels.pending=false;
    auto emit_start=std::chrono::steady_clock::now();
    auto& items=voxels.items;items.clear();auto& blocks=voxels.blocks;blocks.clear();
    uint64_t object_start=out.draw_objects.size(),cursor=object_start;uint32_t stale=0;
    // Resident main view: a main-view record whose parts are all live and resident takes bucket positions here (in
    // record order, so each bucket stays near to far); the fill copies their resident commands and marks their draws
    // outside main. Any other record keeps the per-draw main path.
    const bool resident=voxel_resident_allowed();auto& buckets=out.voxel_resident_buckets;uint32_t resident_first=UINT32_MAX,resident_parts=0;
    auto bucket_of=[&](const auto& b,bool early){for(uint32_t k=0;k<buckets.size();++k){const auto& x=buckets[k];
            if(x.pipeline==b.vx_pipeline&&x.early==early&&x.vertices==b.vx_vertices&&x.indices==b.vx_indices)return k;}
        buckets.push_back({b.vx_pipeline,early,b.vx_vertices,b.vx_indices,0,0});return uint32_t(buckets.size()-1);};
    // Resident cascades: each caster part of a resident record takes a position in its (cascade, shadow pipeline, page)
    // bucket for every cascade of its record. Consecutive cells mostly share a page: the last bucket per cascade and
    // pipeline is tried first.
    const bool shadow=voxel_shadow_allowed();auto& shadow_buckets=out.voxel_shadow_buckets;auto& shadow_entries=voxels.shadow_entries;shadow_entries.clear();uint32_t shadow_first=UINT32_MAX;
    uint32_t shadow_last[8][2];for(auto& row:shadow_last)row[0]=row[1]=UINT32_MAX;
    auto shadow_bucket_of=[&](uint32_t c,const auto& b){const uint32_t pipeline=uint32_t(b.vx_pipeline)+32,lane=b.vx_pipeline==21?1u:0u;uint32_t& last=shadow_last[c][lane];
        auto same=[&](const auto& x){return x.cascade==c&&x.pipeline==pipeline&&x.vertices==b.vx_vertices&&x.indices==b.vx_indices;};
        if(last!=UINT32_MAX&&same(shadow_buckets[last]))return last;
        for(uint32_t k=0;k<shadow_buckets.size();++k)if(same(shadow_buckets[k]))return last=k;
        shadow_buckets.push_back({c,pipeline,b.vx_vertices,b.vx_indices,0,0});return last=uint32_t(shadow_buckets.size()-1);};
    // Serial pass: the checks, recipe validation (it writes the shared recipe) and the offsets, in order, from the
    // compact briefs. The draw records and constants are written afterwards, on the pool for large frames: building
    // about 8,800 records serially took 0.9 ms a frame at a planet, and the next native call waits for it.
    // A cell's parts of one layout get identical constants (they come from the cell's record alone), so they share
    // one block: at a planet about 12 parts a cell, so a tenth of the bytes written, copied and uploaded.
    // The frame's object bytes grow with the scene. Past the device's arena bound (world_arena_limit) the record that
    // does not fit and every later one are dropped for this frame, counted (drop_for_capacity), instead of failing it.
    // The voxel twins bind the object buffer whole as one storage range, so their draws also stay inside
    // maxStorageBufferRange (and the 24-bit firstInstance offset); past either, a record keeps the per-draw path.
    const uint64_t twin_limit=std::min<uint64_t>(1ull<<28,world_storage_range);bool over=false;
    for(const auto& r:voxels.records){
        auto found=voxels.cells.find(r.handle);if(found==voxels.cells.end()){++stale;continue;}
        std::array<uint32_t,4> block_at;block_at.fill(UINT32_MAX);size_t record_first=items.size(),blocks_first=blocks.size();const uint64_t cursor_first=cursor;bool all=true;
        for(const auto& part:found->second){
            uint32_t index=uint32_t(part.recipe)-1,generation=uint32_t(part.recipe>>32);
            if(index>=world.recipes.size()||index>=world.recipe_brief.size()){++stale;all=false;continue;}
            const auto* brief=&world.recipe_brief[index];if(!brief->alive||brief->generation!=generation){++stale;all=false;continue;}
            if(!brief->valid){validate_world_recipe(world.recipes[index]);brief=&world.recipe_brief[index];}
            all=all&&brief->vx_resident;
            if(brief->instanced||brief->object_bytes!=voxels.layouts[part.layout].size)throw std::runtime_error("voxel cell recipe contract mismatch");
            uint32_t at;if(part.layout<block_at.size()&&block_at[part.layout]!=UINT32_MAX)at=block_at[part.layout];
            else{if(cursor+world_align(brief->object_bytes)>world_arena_limit){over=true;drop_for_capacity("voxel cell frame",cursor+world_align(brief->object_bytes),world_arena_limit);break;}
                at=uint32_t(cursor);blocks.push_back({&r,part.layout,at});if(part.layout<block_at.size())block_at[part.layout]=at;cursor+=world_align(brief->object_bytes);}
            items.push_back({&r,part.layout,at,index,generation});
        }
        if(over){items.resize(record_first);blocks.resize(blocks_first);cursor=cursor_first;break;}
        // firstInstance carries object offset / 16 in 24 bits.
        const bool whole=resident&&!(r.flags&4096u)&&all;const uint32_t cascades=r.cascades&255u;
        if(shadow&&all&&cascades&&!(r.flags&(512u|8192u))&&record_first<items.size()&&cursor<=twin_limit){
            if(shadow_first==UINT32_MAX)shadow_first=uint32_t(record_first);
            for(size_t k=record_first;k<items.size();++k){auto& item=items[k];item.cascades=uint8_t(cascades);const auto& b=world.recipe_brief[item.recipe];
                for(uint32_t m=cascades;m;m&=m-1){const uint32_t bucket=shadow_bucket_of(uint32_t(std::countr_zero(m)),b);shadow_entries.push_back({uint32_t(k),bucket,shadow_buckets[bucket].count++});}}}
        if(whole&&record_first<items.size()&&cursor<=twin_limit){const bool early=r.dither<=0.f;
            if(resident_first==UINT32_MAX)resident_first=uint32_t(record_first);
            for(size_t k=record_first;k<items.size();++k){auto& item=items[k];item.bucket=bucket_of(world.recipe_brief[item.recipe],early);item.resident=buckets[item.bucket].count++;++resident_parts;}}
    }
    // Early (undithered) buckets first: they fill depth for the rest.
    {uint32_t at=0;for(int pass=0;pass<2;++pass)for(auto& b:buckets)if(b.early==(pass==0)){b.first=at;at+=b.count;}
     out.voxel_resident_commands.resize(resident_parts);out.voxel_resident_draws.resize(resident_parts);
     at=0;for(auto& b:shadow_buckets){b.first=at;at+=b.count;}out.voxel_shadow_commands.resize(shadow_entries.size());out.voxel_shadow_draws.resize(shadow_entries.size());}
    if(world.voxel_indexed_requested&&!world.voxel_resident_requested)voxel_group_windows(items);
    auto emit_listed=std::chrono::steady_clock::now();
    size_t draw_start=out.draws.size();
    out.draws.resize(draw_start+items.size());WorldDraw* draws=out.draws.data()+draw_start;
    out.draw_objects.resize(size_t(cursor));uint8_t* objects=out.draw_objects.data();
    const bool indexed=world.voxel_indexed_requested&&!world.voxel_resident_requested;
    if(resident_first!=UINT32_MAX)out.voxel_resident_set_draw=uint32_t(draw_start+resident_first);
    if(shadow_first!=UINT32_MAX)out.voxel_shadow_set_draw=uint32_t(draw_start+shadow_first);
    if(indexed){out.voxel_first=uint32_t(draw_start);out.voxel_commands.resize(items.size());out.voxel_run_end.resize(items.size());}
    auto fill=[&](uint32_t k){const auto& item=items[k];const auto& r=*item.record;const auto& l=voxels.layouts[item.layout];
        auto& recipe=world.recipes[item.recipe];if(recipe.packet.object_bytes!=l.size)throw std::runtime_error("voxel cell recipe contract mismatch");
        WorldDraw& own=draws[k];own=WorldDraw{};own.packet=recipe.packet;own.packet.instance_count=1;own.packet.flags=r.flags;own.packet.reserved=r.cascades;std::memcpy(own.packet.origin,r.origin,12);own.packet.radius=r.radius;
        own.recipe=&recipe;own.recipe_generation=item.generation;own.undithered=r.dither<=0.f;own.geometry=recipe.geometry;own.object_at=item.object_at;own.object_n=recipe.packet.object_bytes;own.resident_cascades=item.cascades;
        if(indexed)out.voxel_run_end[k]=voxel_command(own,out.voxel_commands[k]);
        if(item.resident!=UINT32_MAX){own.packet.flags|=4096u;const auto& b=world.recipe_brief[item.recipe];const uint32_t at=out.voxel_resident_buckets[item.bucket].first+item.resident;
            out.voxel_resident_commands[at]={b.vx_count,1u,b.vx_first,b.vx_vertex,(uint32_t(b.vx_group)<<24)|(item.object_at/16)};out.voxel_resident_draws[at]=uint32_t(draw_start+k);}};
    auto write=[&](uint32_t k){const auto& block=blocks[k];const auto& r=*block.record;const auto& l=voxels.layouts[block.layout];uint8_t* o=objects+block.object_at;
        std::memset(o,0,l.size);auto put=[&](uint32_t at,std::initializer_list<float> values){std::memcpy(o+at,values.begin(),values.size()*4);};
        put(l.lod,{r.lod});put(l.offset,{r.offset[0],r.offset[1],r.offset[2]});put(l.scale,{r.scale,r.scale,r.scale});
        put(l.radius,{r.spherize_radius});put(l.start,{r.spherize_start});put(l.center,{r.spherize_center[0],r.spherize_center[1],r.spherize_center[2]});
        std::memcpy(o+l.row0,r.rows,16);std::memcpy(o+l.row1,r.rows+4,16);std::memcpy(o+l.row2,r.rows+8,16);
        put(l.color,{1,1,1});put(l.emissive,{1});put(l.alpha,{r.dither,0});};
    auto shadow_write=[&](uint32_t j){const auto& e=shadow_entries[j];const auto& item=items[e.item];const auto& b=world.recipe_brief[item.recipe];const uint32_t at=out.voxel_shadow_buckets[e.bucket].first+e.at;
        out.voxel_shadow_commands[at]={b.vx_count,1u,b.vx_first,b.vx_vertex,item.object_at/16};out.voxel_shadow_draws[at]=uint32_t(draw_start+e.item);};
    auto emit_sized=std::chrono::steady_clock::now();
    uint32_t n=uint32_t(items.size()),b=uint32_t(blocks.size()),se=uint32_t(shadow_entries.size());
    // Chunks of about 512 draws (and their share of the blocks): one shared index per item contended across the lanes.
    if(n>=1024){uint32_t chunks=std::min(32u,(n+511)/512);sevk_jobs::parallel_for(sevk_jobs::Upload,sevk_jobs::Priority::High,4,chunks,[&](uint32_t c){
        for(uint32_t k=uint32_t(uint64_t(n)*c/chunks),end=uint32_t(uint64_t(n)*(c+1)/chunks);k<end;++k)fill(k);
        for(uint32_t k=uint32_t(uint64_t(b)*c/chunks),end=uint32_t(uint64_t(b)*(c+1)/chunks);k<end;++k)write(k);
        for(uint32_t k=uint32_t(uint64_t(se)*c/chunks),end=uint32_t(uint64_t(se)*(c+1)/chunks);k<end;++k)shadow_write(k);});}
    else{for(uint32_t k=0;k<n;++k)fill(k);for(uint32_t k=0;k<b;++k)write(k);for(uint32_t k=0;k<se;++k)shadow_write(k);}
    if(indexed)voxel_build_runs(out,draw_start,n);
    {auto us=[](auto a,auto b){return std::chrono::duration<double,std::micro>(b-a).count();};auto end=std::chrono::steady_clock::now();
        uint32_t main=0,probe_only=0,shadow_only=0;for(const auto& item:items){uint32_t f=item.record->flags;if(!(f&4096u))++main;else if(!(f&16384u))++probe_only;else ++shadow_only;}
        voxel_emit_main=main;voxel_emit_probe_only=probe_only;voxel_emit_shadow_only=shadow_only;
        voxel_emit_list_us=us(emit_start,emit_listed);voxel_emit_size_us=us(emit_listed,emit_sized);voxel_emit_fill_us=us(emit_sized,end);}
    out.validation_stats.draws+=n;out.queue_work.draws+=n;out.recipe_stats.draws+=n;out.recipe_stats.geometry_reused+=n;cells_emit_uncounted+=n;
    voxels.stats.records=uint32_t(voxels.records.size());voxels.stats.draws=n;voxels.stats.stale=stale;voxels.stats.object_bytes=cursor-object_start;
    ++voxels.stats.frames;voxels.stats.draws_total+=n;voxels.stats.stale_total+=stale;
}
