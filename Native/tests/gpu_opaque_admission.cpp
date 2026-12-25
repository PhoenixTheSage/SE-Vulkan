#include "se_vulkan.h"
#include "../src/gpu_opaque_admission.h"
#include <stdexcept>
#include <iostream>
void require(bool value){if(!value)throw std::runtime_error("opaque admission contract");}
int main(){
    SevkGpuOpaqueCapabilities c{sizeof(c),SEVK_ABI_VERSION};c.available_features=255;
    c.max_draw_count=65536;c.max_storage_range=128u*1024*1024;
    c.max_stage_storage=c.max_set_storage=gpu_opaque::storage_capacity;c.max_stage_textures=c.max_set_textures=8192;
    c.max_group_invocations=c.max_group_x=64;c.max_stage_resources=8192+gpu_opaque::storage_capacity+1;gpu_opaque::admit(c);
    require(c.supported&&!c.enabled);c.requested=1;gpu_opaque::admit(c);require(c.enabled);
    for(uint32_t bit=1;bit<=128;bit*=2){auto missing=c;missing.available_features&=~bit;gpu_opaque::admit(missing);require(!missing.supported&&!missing.enabled&&missing.missing_features==bit);}
    for(uint32_t field=0;field<8;field++){auto missing=c;uint32_t* limits=&missing.max_draw_count;limits[field]=0;gpu_opaque::admit(missing);require(!missing.enabled&&missing.insufficient_limits);}
    auto stage=c;stage.max_stage_resources--;gpu_opaque::admit(stage);require(!stage.enabled&&(stage.insufficient_limits&SEVK_OPAQUE_TEXTURE_DESCRIPTORS));
    // Scene bindings follow the device, not the admission floor: a 4 GiB-range device is not held to 128 MiB, and
    // byte offsets stay inside 32 bits.
    require(gpu_opaque::binding_range(0)==gpu_opaque::storage_range);
    require(gpu_opaque::binding_range(gpu_opaque::storage_range)==gpu_opaque::storage_range);
    require(gpu_opaque::binding_range(1ull<<30)==(1ull<<30));
    require(gpu_opaque::binding_range(UINT32_MAX)<=UINT32_MAX&&gpu_opaque::binding_range(UINT32_MAX)>(4095ull<<20));
    require(gpu_opaque::binding_range(1ull<<40)<=UINT32_MAX);
    // The 65k-block paste (1,056,064 reference rows of 128 bytes) fits any device past the floor.
    require(1056065ull*128<=gpu_opaque::binding_range(1ull<<30));
    // Material texture slots follow the device's descriptor limits when variable descriptor counts are available.
    require(c.texture_capacity==gpu_opaque::texture_floor);
    require(gpu_opaque::texture_capacity(c,false)==gpu_opaque::texture_floor);
    require(gpu_opaque::texture_capacity(c,true)==8192-gpu_opaque::texture_reserve);
    auto large=c;large.max_stage_textures=large.max_set_textures=1048576;large.max_stage_resources=UINT32_MAX;
    require(gpu_opaque::texture_capacity(large,true)==1048576-gpu_opaque::texture_reserve);
    auto unlimited=large;unlimited.max_stage_textures=unlimited.max_set_textures=UINT32_MAX;require(gpu_opaque::texture_capacity(unlimited,true)==(1u<<24)-gpu_opaque::texture_reserve);
    auto resources=large;resources.max_stage_resources=20000;require(gpu_opaque::texture_capacity(resources,true)==20000-gpu_opaque::storage_capacity-1-gpu_opaque::texture_reserve);
    // Slots: at least the floor, a quarter of headroom, powers of two, never past the device.
    require(gpu_opaque::texture_slots(0,1u<<20)==4096&&gpu_opaque::texture_slots(833,1u<<20)==4096);
    require(gpu_opaque::texture_slots(3277,1u<<20)==4096&&gpu_opaque::texture_slots(3278,1u<<20)==8192);
    require(gpu_opaque::texture_slots(20000,1u<<20)==32768&&gpu_opaque::texture_slots(20000,24000)==24000);
    require(gpu_opaque::texture_slots(5000,gpu_opaque::texture_floor)==gpu_opaque::texture_floor);
    std::cout<<"GPU opaque optional admission and bounded limit contracts passed\n";
}
