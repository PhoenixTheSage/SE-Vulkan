#pragma once
// SE_VULKAN_DESCRIPTOR_SITES=<file>: diagnostic census of descriptor work by call site. Each wrapped call
// site counts its calls and items (writes, bound sets) with relaxed atomics; the renderer writes the table
// at shutdown, with queue submissions as the frame count. Off (one predictable branch per call) otherwise.
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>

namespace descriptor_sites {
struct Site {const char* file;int line;const char* api;std::atomic<uint64_t> calls{0},items{0};Site* next{};};
inline std::atomic<Site*> head{nullptr};
inline const char* path(){static const char* value=[]{const char* v=std::getenv("SE_VULKAN_DESCRIPTOR_SITES");return v&&*v?v:nullptr;}();return value;}
inline bool enabled(){static const bool value=path()!=nullptr;return value;}
struct Reg {explicit Reg(Site& s){s.next=head.load();while(!head.compare_exchange_weak(s.next,&s)){}}};
inline void count(Site& s,uint64_t items){s.calls.fetch_add(1,std::memory_order_relaxed);s.items.fetch_add(items,std::memory_order_relaxed);}
inline void write(){
    if(!enabled())return;
    FILE* f=std::fopen(path(),"w");if(!f)return;
    std::fprintf(f,"file,line,api,calls,items\n");
    for(Site* s=head.load();s;s=s->next){uint64_t c=s->calls.load();if(!c)continue;
        const char* name=s->file;for(const char* p=s->file;*p;++p)if(*p=='/'||*p=='\\')name=p+1;
        std::fprintf(f,"%s,%d,%s,%llu,%llu\n",name,s->line,s->api,(unsigned long long)c,(unsigned long long)s->items.load());}
    std::fclose(f);
}
}
#define SEVK_DESCRIPTOR_SITE(api,items) do{if(descriptor_sites::enabled()){static descriptor_sites::Site sevk_site{__FILE__,__LINE__,api};static descriptor_sites::Reg sevk_reg(sevk_site);descriptor_sites::count(sevk_site,uint64_t(items));}}while(0)
