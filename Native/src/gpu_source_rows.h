#pragma once
#include <algorithm>
#include <cstdint>
#include <vector>

namespace gpu_scene {
// Reusable rows of the published instance-source table (Docs/Performance-2026-12-22-ExplosionStall.md). A source
// no published actor references any more gives its rows back, and later sources take them instead of appending
// past source_used, so combat damage (each damaged grid cell rebuilds its instance buffer as a new source) no longer
// fills the spare rows and forces a publication.
//
// Two lifetimes guard a retired range:
// - Frames queued before the retirement can still carry actor rows that point at it, and they are latched and
//   submitted later. The range waits `settle` queued frames (longer than the queue/latch pipeline), then takes the
//   stamp of the newest submission.
// - The GPU reads it until that submission completes on the timeline. Only then is it free.
// Cube and non-cube rows never share a range. Tombstone and spare actor slots keep the source range of the actor
// they replaced, and validation reads a cube actor's rows, so every row ever written to a range must stay valid for
// the kind that first held it.
class SourceRows {
public:
    struct Range {uint32_t first{},rows{};};
    // A publication lays the table out anew: nothing retired or free carries over.
    void reset(){free_[0].clear();free_[1].clear();pending_.clear();timed_.clear();}
    void retire(uint32_t first,uint32_t rows,bool cube,uint64_t frame){if(rows)pending_.push_back({{first,rows},cube,frame,0});}
    // Each queued frame: `frame` counts queued frames; `submitted` is the newest submitted timeline value and
    // `completed` the newest completed one.
    void advance(uint64_t frame,uint64_t submitted,uint64_t completed,uint64_t settle){
        auto keep=pending_.begin();for(auto it=pending_.begin();it!=pending_.end();++it){
            if(frame>=it->frame+settle){auto t=*it;t.stamp=submitted;timed_.push_back(t);}else *keep++=*it;}
        pending_.erase(keep,pending_.end());
        auto hold=timed_.begin();for(auto it=timed_.begin();it!=timed_.end();++it){if(completed>=it->stamp)release(it->range,it->cube);else *hold++=*it;}
        timed_.erase(hold,timed_.end());
    }
    // First fit among freed ranges of the same kind: the first row, or UINT32_MAX when none fits.
    uint32_t take(uint32_t rows,bool cube){
        if(!rows)return UINT32_MAX;auto& list=free_[cube];
        for(auto it=list.begin();it!=list.end();++it)if(it->rows>=rows){uint32_t first=it->first;it->first+=rows;it->rows-=rows;if(!it->rows)list.erase(it);return first;}
        return UINT32_MAX;
    }
    // A range taken by a plan that was then abandoned goes straight back: no actor ever pointed at it.
    void give_back(uint32_t first,uint32_t rows,bool cube){if(rows)release({first,rows},cube);}
    uint64_t free_rows(bool cube)const{uint64_t n=0;for(auto& r:free_[cube])n+=r.rows;return n;}
    size_t waiting()const{return pending_.size()+timed_.size();}
private:
    struct Retired {Range range;bool cube{};uint64_t frame{},stamp{};};
    // Sorted by first row; adjacent ranges merge, so freed neighbours can hold a larger source.
    void release(Range r,bool cube){
        auto& list=free_[cube];auto at=std::lower_bound(list.begin(),list.end(),r.first,[](const Range& a,uint32_t first){return a.first<first;});
        at=list.insert(at,r);
        if(at+1!=list.end()&&at->first+at->rows==(at+1)->first){at->rows+=(at+1)->rows;list.erase(at+1);}
        if(at!=list.begin()&&(at-1)->first+(at-1)->rows==at->first){(at-1)->rows+=at->rows;list.erase(at);}
    }
    std::vector<Range> free_[2];std::vector<Retired> pending_,timed_;
};
}
