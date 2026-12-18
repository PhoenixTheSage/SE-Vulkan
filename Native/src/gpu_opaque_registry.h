#pragma once
#include "native_pass_scene.h"
#include "se_vulkan.h"
#include "se_gpu_opaque_reference.h"
#include "gpu_appearance_arena.h"
#include "old_part_order.h"
#include <algorithm>
#include <cstring>
#include <set>
#include <unordered_map>
#include <unordered_set>

// Committed source data only. This registry never selects a view/LOD, generates
// an instance plane, or expands a WorldDraw packet. GPU publication consumes its
// immutable topology and changed actor/source inputs.
namespace gpu_scene {
struct Geometry {
    uint64_t mesh{},generation{},vertex_page{},index_page{};
    uint32_t first{},count{};int32_t vertex_offset{};
    bool operator==(const Geometry&)const=default;
};
struct Material {
    uint32_t identity{},colour_pipeline{},depth_pipeline{},forward_pipeline{},flags{};
    std::array<uint64_t,4> textures{};
};
struct Part {Geometry geometry;Material material;bool colour=true,depth=true,forward=true,masked{};SevkOldPartOrder old_order{};};
struct DepthPiece {uint32_t first,count,material;};
struct DepthSegment {Part range;std::vector<DepthPiece> pieces;};
struct Model {std::vector<Part> parts;bool old{};std::vector<DepthSegment> depth;};
struct Source {std::vector<uint8_t> bytes;bool cube{};};
struct Family {std::vector<float> thresholds;std::vector<std::shared_ptr<const Model>> levels;bool old{};};
// A texture-only family change leaves every geometric and pipeline contract
// intact, including depth segment construction and coverage identities.
inline bool compatible_bindings(const Family& a,const Family& b){
    if(a.old!=b.old||a.thresholds!=b.thresholds||a.levels.size()!=b.levels.size())return false;
    for(size_t lod=0;lod<a.levels.size();lod++){auto& x=*a.levels[lod];auto& y=*b.levels[lod];if(x.old!=y.old||x.parts.size()!=y.parts.size())return false;
        for(size_t p=0;p<x.parts.size();p++){auto& m=x.parts[p];auto& n=y.parts[p];auto& s=m.material;auto& t=n.material;
            if(m.geometry!=n.geometry||m.colour!=n.colour||m.depth!=n.depth||m.forward!=n.forward||m.masked!=n.masked||!old_order_equal(m.old_order,n.old_order)||s.identity!=t.identity||s.colour_pipeline!=t.colour_pipeline||s.depth_pipeline!=t.depth_pipeline||s.forward_pipeline!=t.forward_pipeline||s.flags!=t.flags)return false;}}
    return true;
}
inline std::vector<std::array<uint64_t,4>> binding_textures(const Family& family){
    std::vector<std::array<uint64_t,4>> output;
    for(auto& level:family.levels){for(auto& p:level->parts)if(p.colour||p.forward)output.push_back(p.material.textures);
        for(auto& segment:level->depth)for(size_t first=0;first<segment.pieces.size();first+=32){size_t count=std::min(size_t(32),segment.pieces.size()-first);output.push_back(segment.range.material.textures);if(count>1)for(size_t p=0;p<count;p++)output.push_back(segment.range.material.textures);}}
    return output;
}
struct Appearance {uint32_t material{},visible=1;std::array<uint16_t,4> colour{0x3c00,0x3c00,0x3c00,0x3c00};std::array<float,4> old_colour{1,1,1,1};bool operator==(const Appearance&)const=default;};
struct Actor {
    SevkOpaqueActor input{};uint64_t family{},source{},group{};
    uint32_t source_first{},source_count=1;
    std::array<uint8_t,128> object{};std::vector<Appearance> appearances;
    SevkOpaqueSelector selector{};bool replace_appearance=true;
    // Root-relative pose binding (see SevkGpuSceneActor); root_bound false leaves the pose as supplied.
    bool root_bound{};uint32_t root_owner{};std::array<double,12> root_relative{};float root_scale=1;std::array<float,3> root_local_min{},root_local_max{};
};
struct RootPose {std::array<double,12> world{};float scale=1;};
// world = relative x root (row vectors), written into the pose exactly as the managed GpuInput writes a world matrix:
// translation, basis (column-major M11 M21 M31 ...), bounds as VRageMath's BoundingBox.Transform(MatrixD), scale, and
// the parent inverse when the pose carries one (flags&4).
inline void compose_root_pose(SevkOpaqueActor& pose,const Actor& actor,const RootPose& root){
    const auto& r=actor.root_relative;const auto& p=root.world;double w[12];
    for(int i=0;i<3;i++)for(int c=0;c<3;c++)w[i*3+c]=r[i*3]*p[c]+r[i*3+1]*p[3+c]+r[i*3+2]*p[6+c];
    for(int c=0;c<3;c++)w[9+c]=r[9]*p[c]+r[10]*p[3+c]+r[11]*p[6+c]+p[9+c];
    for(int c=0;c<3;c++)pose.translation[c]=w[9+c];
    for(int c=0;c<3;c++)for(int i=0;i<3;i++)pose.basis[c*3+i]=float(w[i*3+c]);
    double mn[3],mx[3];for(int c=0;c<3;c++)mn[c]=mx[c]=w[9+c];
    for(int i=0;i<3;i++)for(int c=0;c<3;c++){double a=w[i*3+c]*double(actor.root_local_min[i]),b=w[i*3+c]*double(actor.root_local_max[i]);mn[c]+=std::min(a,b);mx[c]+=std::max(a,b);}
    for(int c=0;c<3;c++){pose.minimum[c]=mn[c];pose.maximum[c]=mx[c];}
    float scale=root.scale*actor.root_scale;pose.scale=scale>0?scale:1.f;
    if(pose.flags&4){
        double a=w[0],b=w[1],c=w[2],d=w[3],e=w[4],f=w[5],g=w[6],h=w[7],k=w[8];double A=e*k-f*h,B=-(d*k-f*g),C=d*h-e*g,det=a*A+b*B+c*C;
        if(det!=0&&std::isfinite(det)){double s=1/det;double inv[9]={A*s,-(b*k-c*h)*s,(b*f-c*e)*s,B*s,(a*k-c*g)*s,-(a*f-c*d)*s,C*s,-(a*h-b*g)*s,(a*e-b*d)*s};
            double t[3];for(int col=0;col<3;col++)t[col]=-(w[9]*inv[col]+w[10]*inv[3+col]+w[11]*inv[6+col]);
            // Managed order: M11 M21 M31 M41, M12 M22 M32 M42, M13 M23 M33 M43 of the inverse.
            for(int col=0;col<3;col++){pose.inverse[col*4]=inv[col];pose.inverse[col*4+1]=inv[3+col];pose.inverse[col*4+2]=inv[6+col];pose.inverse[col*4+3]=t[col];}}
    }
}
struct ResidentActor {
    uint64_t handle{},revision{};Actor input;
    std::shared_ptr<const Family> family;
    std::shared_ptr<const Source> source;
    uint64_t appearance_revision{};
};
struct BatchKey {
    uint64_t vertices{},indices{};uint32_t colour{},depth{},forward{},flags{};bool old{};
    uint32_t group{},part{};
    SevkOldPartOrder old_order{};
    auto operator<=>(const BatchKey& b)const{return std::tuple_cat(std::tie(group,part,vertices,indices,colour,depth,forward,flags,old),old_order_tuple(old_order))<=>std::tuple_cat(std::tie(b.group,b.part,b.vertices,b.indices,b.colour,b.depth,b.forward,b.flags,b.old),old_order_tuple(b.old_order));}
};
inline BatchKey batch_key(const Part& p,bool old,uint32_t family,uint32_t part){return {p.geometry.vertex_page,p.geometry.index_page,p.material.colour_pipeline,p.material.depth_pipeline,p.material.forward_pipeline,p.material.flags,old,old?0u:family+1,old?0u:part,old?p.old_order:SevkOldPartOrder{}};}
struct Snapshot {
    uint64_t topology{},revision{};
    std::vector<ResidentActor> actors;
    std::vector<std::shared_ptr<const Family>> families;
    std::vector<std::shared_ptr<const Source>> sources;
    std::vector<BatchKey> batches;
};
struct Upload {
    Snapshot source;
    std::vector<SevkOpaqueActor> actors;std::vector<SevkOpaqueFamily> families;
    std::vector<SevkOpaquePart> parts;std::vector<SevkOpaqueStockBatch> batches;
    std::vector<uint64_t> part_meshes,textures,handles;
    std::vector<uint8_t> sources,objects;std::vector<SevkOpaqueSelector> selectors;
    std::vector<SevkOpaqueAppearance> appearances;std::vector<SevkOpaqueAppearanceUpdate> appearance_updates;
};
// One family's immutable publication rows: its family input and its parts (colour/forward parts, then depth segments
// and their split pieces), numbered from part_base. batch_of(key,part) gives a part's batch index and texture(id) a
// texture's material slot. Publication (Registry::upload) and in-place family appends both build rows here.
template<class BatchOf,class TextureOf>
inline SevkOpaqueFamily emit_family(const Family& family,uint32_t f,uint32_t part_base,std::vector<SevkOpaquePart>& parts,std::vector<uint64_t>& part_meshes,BatchOf&& batch_of,TextureOf&& texture){
    SevkOpaqueFamily input{};input.generation=1;input.first_part=part_base+uint32_t(parts.size());input.threshold_count=uint32_t(family.thresholds.size());std::copy(family.thresholds.begin(),family.thresholds.end(),input.thresholds);
    auto append=[&](const Part& part,uint32_t lod,bool old,uint32_t flags,std::span<const DepthPiece> coverage,uint32_t ordinal){
        uint32_t batch=batch_of(batch_key(part,old,f,ordinal),part);
        SevkOpaquePart p{};p.family=f;p.lod=lod;p.first_index=part.geometry.first;p.index_count=part.geometry.count;p.material=part.material.identity;p.flags=flags;p.generation=1;p.reserved=batch;
        for(uint32_t t=0;t<4;t++)p.textures[t]=texture(part.material.textures[t]);p.coverage_count=uint32_t(coverage.size());for(uint32_t t=0;t<coverage.size();t++)p.coverage_materials[t]=coverage[t].material;
        parts.push_back(p);part_meshes.push_back(part.geometry.mesh);
    };
    uint32_t ordinal=0;for(uint32_t lod=0;lod<family.levels.size();lod++){auto& model=*family.levels[lod];uint32_t first_ordinal=ordinal;for(auto& part:model.parts){if(part.colour||part.forward)append(part,lod,model.old,2|(part.forward?0u:16u)|(part.colour?0u:32u),{},ordinal);++ordinal;}
        for(auto& segment:model.depth)for(size_t first=0;first<segment.pieces.size();first+=32){auto pieces=std::span(segment.pieces).subspan(first,std::min(size_t(32),segment.pieces.size()-first));Part range=segment.range;range.geometry.first=pieces.front().first;range.geometry.count=pieces.back().first+pieces.back().count-range.geometry.first;
            auto source=std::find_if(model.parts.begin(),model.parts.end(),[&](const Part& p){return p.geometry.mesh==segment.range.geometry.mesh&&p.geometry.first==segment.range.geometry.first;});if(source==model.parts.end())throw std::runtime_error("depth segment lost its source part");uint32_t depth_ordinal=first_ordinal+uint32_t(source-model.parts.begin());
            append(range,lod,model.old,1|(pieces.size()>1?4u:0u),pieces.size()>1?pieces:std::span<const DepthPiece>{},depth_ordinal);
            if(pieces.size()>1)for(auto& piece:pieces){Part split=range;split.geometry.first=piece.first;split.geometry.count=piece.count;split.material.identity=piece.material;append(split,lod,model.old,1|8,pieces,depth_ordinal);}
        }
    }input.part_count=part_base+uint32_t(parts.size())-input.first_part;return input;
}
class Registry {
    native_pass::Handles<std::shared_ptr<const Model>> models;
    native_pass::Handles<std::shared_ptr<const Family>> families;
    native_pass::Handles<std::shared_ptr<const Source>> sources;
    native_pass::Handles<ResidentActor> actors;
    std::unordered_map<uint32_t,uint64_t> owners;
    // Dirty actor handles: a flat list, unique through each slot's mark (the handle that listed it), instead of a node
    // set that allocated and freed a node per moved actor per frame. A removed actor's stale handle stays until the
    // next acknowledgement; readers skip handles that no longer resolve. Readers sort it (the former set order).
    std::vector<uint64_t> dirty,dirty_marks;
    void mark_dirty(uint64_t h){uint32_t slot=uint32_t(h)-1;if(slot>=dirty_marks.size())dirty_marks.resize(size_t(slot)+1);if(dirty_marks[slot]!=h){dirty_marks[slot]=h;dirty.push_back(h);}}
    void unmark_dirty(uint64_t h){uint32_t slot=uint32_t(h)-1;if(slot<dirty_marks.size()&&dirty_marks[slot]==h)dirty_marks[slot]=0;}
    std::unordered_map<uint32_t,std::vector<uint64_t>> root_children;std::unordered_map<uint32_t,RootPose> root_poses;uint64_t root_recomposed_{};
    void bind_root(uint64_t h,const Actor* before,const Actor* after){
        if(before&&before->root_bound&&!(after&&after->root_bound&&after->root_owner==before->root_owner)){auto found=root_children.find(before->root_owner);if(found!=root_children.end()){std::erase(found->second,h);if(found->second.empty())root_children.erase(found);}}
        if(after&&after->root_bound&&!(before&&before->root_bound&&before->root_owner==after->root_owner))root_children[after->root_owner].push_back(h);}
    std::array<uint64_t,5> topology_counts_{};
    uint64_t topology_=1,revision_=1;uint32_t selector_generation{};
    // preserved: when given, a pose-only actor (replace_appearance false) keeps previous's validated appearance table;
    // update() moves it across instead of copying and re-validating it here.
    ResidentActor resolve(Actor actor,const ResidentActor* previous=nullptr,bool* preserved=nullptr){
        auto family=previous&&previous->input.family==actor.family?previous->family:families.get(actor.family);
        if(!actor.input.owner||!actor.input.generation||actor.input.family||actor.input.source_first)
            throw std::runtime_error("resident actor supplies unresolved GPU table indices");
        if(actor.root_bound){for(double d:actor.root_relative)if(!std::isfinite(d))throw std::runtime_error("invalid resident root-relative pose");for(int k=0;k<3;k++)if(!std::isfinite(actor.root_local_min[k])||!std::isfinite(actor.root_local_max[k])||actor.root_local_min[k]>actor.root_local_max[k])throw std::runtime_error("invalid resident root-relative bounds");if(!std::isfinite(actor.root_scale))throw std::runtime_error("invalid resident root-relative scale");}
        auto& pose=actor.input;if((pose.flags&~255u)||pose.appearance_count||!(pose.scale>0)||!std::isfinite(pose.scale))throw std::runtime_error("invalid resident pose contract");
        for(uint32_t k=0;k<3;k++)if(!std::isfinite(pose.translation[k])||std::abs(pose.translation[k])>1e12||!std::isfinite(pose.minimum[k])||std::abs(pose.minimum[k])>1e12||!std::isfinite(pose.maximum[k])||std::abs(pose.maximum[k])>1e12||pose.minimum[k]>pose.maximum[k]||!std::isfinite(pose.local_minimum[k])||!std::isfinite(pose.local_maximum[k])||pose.local_minimum[k]>pose.local_maximum[k])throw std::runtime_error("invalid resident pose bounds");
        for(float f:pose.basis)if(!std::isfinite(f))throw std::runtime_error("invalid resident basis");for(double d:pose.inverse)if(!std::isfinite(d))throw std::runtime_error("invalid resident parent inverse");for(float f:pose.colour)if(!std::isfinite(f))throw std::runtime_error("invalid resident colour");
        if(bool(actor.input.flags&2)!=family->old)throw std::runtime_error("resident family/input contract differs");
        std::shared_ptr<const Source> source;
        if(family->old){source=previous&&previous->input.source==actor.source?previous->source:sources.get(actor.source);if(!actor.source_count||uint64_t(actor.source_first)+actor.source_count>source->bytes.size()/64||bool(actor.input.flags&32)!=source->cube)
            throw std::runtime_error("resident OLD source range/contract differs");
        }else if(actor.source||actor.source_first||actor.source_count!=1)throw std::runtime_error("resident NEW actor retains a source stream");
        if(!actor.replace_appearance){if(!previous||previous->family!=family)throw std::runtime_error("appearance preservation requires the same resident family");actor.replace_appearance=true;
            if(preserved){*preserved=true;return {0,0,std::move(actor),std::move(family),std::move(source)};}actor.appearances=previous->input.appearances;}
        if(actor.appearances.size()>gpu_opaque::appearance_limit)throw std::runtime_error("resident appearance capacity exceeded");std::vector<uint32_t> materials;materials.reserve(actor.appearances.size());
        for(auto& a:actor.appearances){if(a.visible>1)throw std::runtime_error("resident appearance is ambiguous");materials.push_back(a.material);for(float f:a.old_colour)if(!std::isfinite(f))throw std::runtime_error("invalid OLD resident material colour");}
        std::sort(materials.begin(),materials.end());if(std::adjacent_find(materials.begin(),materials.end())!=materials.end())throw std::runtime_error("resident appearance is ambiguous");
        return {0,0,std::move(actor),std::move(family),std::move(source)};
    }
public:
    uint64_t topology()const{return topology_;}uint64_t revision()const{return revision_;}
    const std::array<uint64_t,5>& topology_counts()const{return topology_counts_;}
    uint64_t register_model(Model model){
        if(model.parts.empty())throw std::runtime_error("resident model has no geometry");
        for(auto& p:model.parts){validate_old_order(p.old_order);if(!model.old&&p.old_order.valid)throw std::runtime_error("NEW model supplied OLD identity");}
        for(auto& p:model.parts)if(!p.geometry.mesh||!p.geometry.generation||!p.geometry.vertex_page||!p.geometry.index_page||!p.geometry.count||p.geometry.count%3||p.geometry.first%3||uint64_t(p.geometry.first)+p.geometry.count>UINT32_MAX||p.geometry.vertex_offset<0||(!p.colour&&!p.depth&&!p.forward))
            throw std::runtime_error("resident model has invalid shared geometry");
        model.depth.clear();bool merge=false;
        for(auto& part:model.parts){if(!part.depth){merge=false;continue;}
            if(merge&&!part.masked&&model.depth.back().range.geometry.mesh==part.geometry.mesh&&model.depth.back().range.geometry.generation==part.geometry.generation&&model.depth.back().range.geometry.first+model.depth.back().range.geometry.count==part.geometry.first&&model.depth.back().range.material.depth_pipeline==part.material.depth_pipeline){auto& last=model.depth.back();last.range.geometry.count+=part.geometry.count;last.pieces.push_back({part.geometry.first,part.geometry.count,part.material.identity});}
            else model.depth.push_back({part,{{part.geometry.first,part.geometry.count,part.material.identity}}});merge=!part.masked;
        }
        return models.add(std::make_shared<const Model>(std::move(model)));
    }
    uint64_t register_source(Source source){
        if(source.bytes.empty()||source.bytes.size()%64)throw std::runtime_error("resident source must contain complete stock instances");
        return sources.add(std::make_shared<const Source>(std::move(source)));
    }
    uint64_t register_family(std::vector<float> thresholds,std::span<const uint64_t> levels){
        if(thresholds.size()>16||levels.size()!=thresholds.size()+1||!std::is_sorted(thresholds.begin(),thresholds.end()))throw std::runtime_error("resident family requires every authored LOD");
        for(auto d:thresholds)if(!std::isfinite(d)||d<0)throw std::runtime_error("resident family threshold is invalid");
        Family family;family.thresholds=std::move(thresholds);
        for(auto h:levels){auto model=models.get(h);if(!family.levels.empty()&&model->old!=family.old)throw std::runtime_error("resident family mixes stock pipelines");family.old=model->old;family.levels.push_back(std::move(model));}
        return families.add(std::make_shared<const Family>(std::move(family)));
    }
    uint64_t register_actor(Actor actor){
        auto resolved=resolve(std::move(actor));uint32_t owner=resolved.input.input.owner;if(owners.count(owner))throw std::runtime_error("resident owner already admitted");
        if(selector_generation==UINT32_MAX)throw std::runtime_error("resident selector generation exhausted");resolved.input.input.generation=++selector_generation;resolved.input.selector.generation=selector_generation;
        auto h=actors.add(std::move(resolved));auto& stored=actors.get(h);stored.handle=h;bind_root(h,nullptr,&stored.input);stored.revision=++revision_;stored.appearance_revision=stored.revision;owners.emplace(owner,h);mark_dirty(h);++topology_;++topology_counts_[0];return h;
    }
    void update(std::span<const std::pair<uint64_t,Actor>> updates){
        struct Staged{uint64_t handle;ResidentActor next;bool preserved;};std::vector<Staged> staged;staged.reserve(updates.size());std::vector<uint64_t> unique;unique.reserve(updates.size());
        for(auto& [h,a]:updates){auto& previous=actors.get(h);unique.push_back(h);if(a.input.owner!=previous.input.input.owner)throw std::runtime_error("resident batch contains duplicate/reassigned owner");
            bool preserved=false;auto next=resolve(a,&previous,&preserved);next.handle=h;
            // Selector is GPU-owned. Pose/material commits cannot import a stale
            // managed selector; handoff is a separate completed-GPU operation.
            next.input.selector=previous.input.selector;next.input.input.generation=previous.input.input.generation;staged.push_back({h,std::move(next),preserved});}
        std::sort(unique.begin(),unique.end());if(std::adjacent_find(unique.begin(),unique.end())!=unique.end())throw std::runtime_error("resident batch contains duplicate/reassigned owner");
        uint32_t resets=0;for(auto& [h,next,preserved]:staged){auto& previous=actors.get(h);if(previous.family->old!=next.family->old||previous.family->thresholds!=next.family->thresholds)++resets;}if(resets>UINT32_MAX-selector_generation)throw std::runtime_error("resident selector generation exhausted");
        for(auto& [h,next,preserved]:staged){auto& previous=actors.get(h);if(preserved)next.input.appearances=std::move(previous.input.appearances);if(previous.family!=next.family)++topology_counts_[2];if(previous.source!=next.source)++topology_counts_[3];if(previous.input.group!=next.input.group)++topology_counts_[4];if(previous.family!=next.family||previous.source!=next.source||previous.input.group!=next.input.group)++topology_;if(previous.family->old!=next.family->old||previous.family->thresholds!=next.family->thresholds)next.input.input.generation=++selector_generation;next.revision=++revision_;next.appearance_revision=preserved||next.input.appearances==previous.input.appearances?previous.appearance_revision:next.revision;bind_root(h,&previous.input,&next.input);previous=std::move(next);mark_dirty(h);}
    }
    void remove_actor(uint64_t handle){auto& actor=actors.get(handle);bind_root(handle,&actor.input,nullptr);owners.erase(actor.input.input.owner);actors.remove(handle);unmark_dirty(handle);++topology_;++revision_;++topology_counts_[1];}
    // A moved root recomposes every bound actor's pose. Pose-only: the topology is unchanged.
    void set_root_poses(std::span<const SevkGpuRootPose> poses){
        for(auto& p:poses){for(double d:p.world)if(!std::isfinite(d))throw std::runtime_error("invalid resident root pose");if(!std::isfinite(p.scale))throw std::runtime_error("invalid resident root scale");}
        // A root re-sent unmoved, or a child whose composed pose is unchanged, keeps its revision: a new revision
        // re-uploads the actor and invalidates its cached shadow depth.
        for(auto& p:poses){auto [entry,added]=root_poses.try_emplace(p.owner);auto& root=entry->second;
            if(!added&&std::equal(root.world.begin(),root.world.end(),p.world)&&root.scale==p.scale)continue;
            std::copy_n(p.world,12,root.world.begin());root.scale=p.scale;
            auto found=root_children.find(p.owner);if(found==root_children.end())continue;
            for(uint64_t h:found->second){auto& actor=actors.get(h);auto pose=actor.input.input;compose_root_pose(pose,actor.input,root);
                if(std::memcmp(&pose,&actor.input.input,sizeof(pose))==0)continue;actor.input.input=pose;actor.revision=++revision_;mark_dirty(h);++root_recomposed_;}}
    }
    uint64_t root_recomposed()const{return root_recomposed_;}
    // A fresh selector generation for a published slot that no registered actor occupies (an in-place tombstone).
    uint32_t reserve_generation(){if(selector_generation==UINT32_MAX)throw std::runtime_error("resident selector generation exhausted");return ++selector_generation;}
    size_t root_bindings()const{size_t n=0;for(auto& [owner,children]:root_children)n+=children.size();return n;}
    void retire_model(uint64_t handle){models.remove(handle);}
    // Families of earlier publications stay in later ones while registered, even with no actors at that moment:
    // a streamed model (a tree type whose sector just left) returns without counting as a new family, so each
    // model costs at most one new-family publication. The publisher drops them if they would not fit.
    std::vector<std::shared_ptr<const Family>> retained_;std::set<const Family*> retained_set_;
    void retain(const std::vector<std::shared_ptr<const Family>>& published){for(auto& f:published)if(retained_set_.insert(f.get()).second)retained_.push_back(f);}
    void drop_retained(){retained_.clear();retained_set_.clear();}
    template<class Keep>void prune_retained(Keep&& keep){std::erase_if(retained_,[&](const std::shared_ptr<const Family>& f){if(keep(*f))return false;retained_set_.erase(f.get());return true;});}
    size_t retained()const{return retained_.size();}
    void retire_family(uint64_t handle){auto family=families.get(handle);if(retained_set_.erase(family.get()))std::erase(retained_,family);families.remove(handle);}
    void retire_source(uint64_t handle){sources.remove(handle);}
    Snapshot snapshot(bool with_retained=true){
        Snapshot output;output.topology=topology_;output.revision=revision_;std::unordered_set<std::shared_ptr<const Family>> fs;output.actors.reserve(actors.slots());std::set<std::shared_ptr<const Source>> ss;std::set<BatchKey> batches;
        actors.each([&](uint64_t,ResidentActor& actor){output.actors.push_back(actor);if(fs.insert(actor.family).second)output.families.push_back(actor.family);if(actor.source)ss.insert(actor.source);});
        if(with_retained)for(auto& family:retained_)if(fs.insert(family).second)output.families.push_back(family);
        for(uint32_t f=0;f<output.families.size();++f){uint32_t ordinal=0;for(auto& model:output.families[f]->levels)for(auto& p:model->parts)batches.insert(batch_key(p,model->old,f,ordinal++));}
        output.sources.assign(ss.begin(),ss.end());output.batches.assign(batches.begin(),batches.end());return output;
    }
    Upload upload(bool with_retained=true){
        Upload output;output.source=snapshot(with_retained);output.textures.push_back(0);
        // Hashed: these only map identities to indices (output order comes from the snapshot).
        std::unordered_map<uint64_t,uint32_t> textures{{0,0}};std::unordered_map<std::shared_ptr<const Family>,uint32_t> family_indices;
        std::unordered_map<std::shared_ptr<const Source>,uint32_t> source_indices;
        {size_t n=output.source.actors.size(),appearances=0;for(auto& a:output.source.actors)appearances+=a.input.appearances.size();
            output.actors.reserve(n);output.handles.reserve(n);output.selectors.reserve(n);output.objects.reserve(n*128);output.appearance_updates.reserve(n);output.appearances.reserve(appearances);}std::map<BatchKey,uint32_t> batch_indices;
        for(uint32_t i=0;i<output.source.batches.size();i++){auto& b=output.source.batches[i];batch_indices[b]=i;output.batches.push_back({0,b.old?1u:0u,b.colour,b.depth,b.forward,b.flags,0});}
        auto texture=[&](uint64_t id){auto [it,added]=textures.emplace(id,uint32_t(output.textures.size()));if(added)output.textures.push_back(id);return it->second;};
        auto batch_of=[&](const BatchKey& key,const Part& part){uint32_t batch=batch_indices.at(key);if(!output.batches[batch].mesh)output.batches[batch].mesh=part.geometry.mesh;return batch;};
        for(uint32_t f=0;f<output.source.families.size();f++){auto& family=output.source.families[f];family_indices[family]=f;
            output.families.push_back(emit_family(*family,f,0,output.parts,output.part_meshes,batch_of,texture));}
        for(auto& source:output.source.sources){source_indices[source]=uint32_t(output.sources.size()/64);output.sources.insert(output.sources.end(),source->bytes.begin(),source->bytes.end());}
        for(uint32_t i=0;i<output.source.actors.size();i++){auto& resident=output.source.actors[i];auto a=resident.input.input;a.family=family_indices.at(resident.family);a.source_first=resident.source?source_indices.at(resident.source)+resident.input.source_first:0;a.source_count=resident.input.source_count;a.appearance_count=0;
            output.actors.push_back(a);output.handles.push_back(resident.handle);output.selectors.push_back(resident.input.selector);output.objects.insert(output.objects.end(),resident.input.object.begin(),resident.input.object.end());
            SevkOpaqueAppearanceUpdate update{i,uint32_t(output.appearances.size()),uint32_t(resident.input.appearances.size()),0};output.appearance_updates.push_back(update);
            for(auto& appearance:resident.input.appearances){SevkOpaqueAppearance entry{};entry.material=appearance.material;entry.visible=appearance.visible;entry.colour[0]=uint32_t(appearance.colour[0])|(uint32_t(appearance.colour[1])<<16);entry.colour[1]=uint32_t(appearance.colour[2])|(uint32_t(appearance.colour[3])<<16);std::copy(appearance.old_colour.begin(),appearance.old_colour.end(),entry.old_colour);output.appearances.push_back(entry);}
        }return output;
    }
    // The same records without copies: valid until the registry next changes.
    std::vector<const ResidentActor*> changed_refs(uint64_t after){std::sort(dirty.begin(),dirty.end());std::vector<const ResidentActor*> output;output.reserve(dirty.size());for(auto h:dirty){if(!actors.valid(h))continue;auto& actor=actors.get(h);if(actor.revision>after)output.push_back(&actor);}return output;}
    std::vector<ResidentActor> changed(uint64_t after){std::sort(dirty.begin(),dirty.end());std::vector<ResidentActor> output;output.reserve(dirty.size());for(auto h:dirty){if(!actors.valid(h))continue;auto& actor=actors.get(h);if(actor.revision>after)output.push_back(actor);}return output;}
    // Through the current revision (every queued frame) nothing dirty stays: clear the set at once.
    void acknowledge(uint64_t through){std::erase_if(dirty,[&](uint64_t h){bool done=through>=revision_||!actors.valid(h)||actors.get(h).revision<=through;if(done)unmark_dirty(h);return done;});}
    const ResidentActor& actor(uint64_t handle){return actors.get(handle);}
    bool contains(uint64_t handle)const{return actors.valid(handle);}
    bool family_in_use(const std::shared_ptr<const Family>& family){bool used=false;actors.each([&](uint64_t,ResidentActor& actor){used|=actor.family==family;});return used;}
    void selector_handoff(uint64_t handle,const SevkOpaqueSelector& selector){actors.get(handle).input.selector=selector;}
};
}
