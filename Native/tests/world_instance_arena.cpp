#include "../src/world_instance_arena.h"
#include "../src/world_texture_validation_cache.h"
#include <unordered_set>
#include <array>
#include <chrono>
#include <iostream>

void require(bool value, const char* message) {
    if (!value) throw std::runtime_error(message);
}
int main(int argc, char**) {
    WorldTextureValidationCache<1> validation;
    std::unordered_set<uint64_t> resources{1,2,3,4,5};uint32_t checks=0;
    auto exists=[&](uint64_t id){++checks;if(!resources.count(id))throw std::runtime_error("missing texture");};
    require(!validation.validate({1,2,3,4},exists) && checks==4,"first material did not validate all roles");
    require(validation.validate({1,2,3,4},exists) && checks==4,"repeated exact tuple was not reused");
    require(!validation.validate({1,2,3,5},exists) && checks==8,"collision skipped a changed texture role");
    bool invalid=false;try{validation.validate({1,2,3,99},exists);}catch(const std::runtime_error&){invalid=true;}
    require(invalid,"missing texture escaped validation after a collision");
    auto before_retry=checks;invalid=false;try{validation.validate({1,2,3,99},exists);}catch(const std::runtime_error&){invalid=true;}
    require(invalid && checks>before_retry,"failed validation was cached");
    resources.erase(4);WorldTextureValidationCache<1> next_call;
    invalid=false;try{next_call.validate({1,2,3,4},exists);}catch(const std::runtime_error&){invalid=true;}
    require(invalid,"a new queue call retained validation of a removed resource");
    resources.insert(4);require(!next_call.validate({1,2,3,4},exists),"restored resource was not validated again");
    std::cout<<"PASS exact material reuse, role collisions, failed validation, removal and new-call ownership\n";
    WorldInstanceArena arena;
    std::array<uint8_t,128> a{}, b{};
    a.fill(17);b.fill(31);
    require(arena.append(a.data(),128)==0,"first offset");
    require(arena.append(a.data(),128)==0 && arena.data.size()==128,"shared stream was copied twice");
    require(arena.append(a.data(),64)==128,"same address with different count aliased");
    require(arena.append(b.data(),128)==192,"distinct streams aliased");
    a.fill(99);
    require(arena.data[0]==17 && arena.data[128]==17 && arena.data[192]==31,"queue did not own a snapshot");
    auto capacity=arena.data.capacity();arena.clear();
    require(arena.append(a.data(),128)==0 && arena.data[0]==99,"pointer reused next frame kept stale bytes");
    require(arena.data.capacity()==capacity,"frame reset discarded storage capacity");
    require(arena.budget==world_capacity::offset_limit,"default instance bound is not the 32-bit offset limit");
    require(world_capacity::arena_limit(0)==world_capacity::offset_limit&&world_capacity::arena_limit(1ull<<40)==world_capacity::offset_limit
        &&world_capacity::arena_limit((1ull<<30)+7)==(1ull<<30),"arena limit does not follow maxBufferSize under the offset bound");
    bool rejected=false;
    {WorldInstanceArena small;small.budget=4096;std::vector<uint8_t> big(4097,1);
     try{small.append(big.data(),4097);}catch(const gpu_opaque::CapacityError&){rejected=true;}
     require(rejected&&small.data.empty(),"stream past the device bound was not refused as capacity before reading source");
     rejected=false;require(small.append(big.data(),4096)==0,"stream at the bound was refused");}
    // Growth past the old 256 MiB constant: a 300 MiB frame of distinct 1 MiB streams.
    {WorldInstanceArena large;std::vector<uint8_t> block(1u<<20,5);
     uint64_t expected=0;for(uint32_t i=0;i<300;++i){uint32_t bytes=uint32_t(block.size())-i;require(large.append(block.data(),bytes)==expected,"large frame lost an offset");expected+=bytes;}
     require(large.data.size()==expected&&expected>256ull*1024*1024,"large frame did not grow past 256 MiB");}
    std::vector<uint8_t> many(4096*64,73);arena.clear();
    for(uint32_t i=0;i<4096;++i)require(arena.append(many.data()+i*64,64)==i*64,"flat lookup growth lost an offset");
    for(uint32_t i=4096;i--;)require(arena.append(many.data()+i*64,64)==i*64,"collision chain did not preserve an existing stream");
    auto table_capacity=arena.offsets.capacity();arena.clear();many[0]=91;
    require(arena.append(many.data(),64)==0 && arena.data[0]==91 && arena.offsets.capacity()==table_capacity,"epoch reset retained a stale snapshot or discarded lookup storage");
    std::cout << "PASS shared stream/count identity, deep copy, frame reset, capacity reuse, device bound and growth past 256 MiB\n";
    if(argc>1){
        constexpr uint32_t streams=256,instances=256,parts=8,frames=200;
        std::vector<uint8_t> source(streams*instances*64,17), expanded;
        WorldInstanceArena shared;
        auto run=[&](bool deduplicate){auto start=std::chrono::steady_clock::now();uint64_t checksum=0;
            for(uint32_t frame=0;frame<frames;++frame){expanded.clear();shared.clear();
                for(uint32_t stream=0;stream<streams;++stream)for(uint32_t part=0;part<parts;++part){auto* p=source.data()+stream*instances*64;
                    if(deduplicate)shared.append(p,instances*64);else expanded.insert(expanded.end(),p,p+instances*64);}
                checksum+=(deduplicate?shared.data:expanded).back();}
            require(checksum==uint64_t(frames)*17,"benchmark checksum");
            return std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count()/frames;};
        run(false);run(true); // Warm storage before measuring.
        auto expanded_ms=run(false),shared_ms=run(true);
        std::cout << "Synthetic queue copy: " << streams << " streams x " << instances << " instances x " << parts << " parts; mean of " << frames
                  << " frames. Expanded=" << expanded_ms << " ms, shared=" << shared_ms << " ms; bytes/frame=" << source.size()*parts << " -> " << source.size() << '\n';
    }
}
