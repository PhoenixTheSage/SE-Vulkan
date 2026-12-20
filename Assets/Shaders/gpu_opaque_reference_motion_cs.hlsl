// Indexed motion actor history on the GPU (indexed_motion.inc). One thread per GPU-scene actor:
// - reads this frame's actor from the slot's SevkOpaqueActor buffer (320 B, se_gpu_opaque_reference.h),
// - finds the same actor in last frame's history (same index first, else a key hash: republication moves actors),
// - writes last frame's 64 B header (rows, source range, valid, fade) read by indexed_attachment.hlsl and GPU velocity owners,
// - writes this frame's history entry and inserts it into this frame's hash for the next frame.
// Matches the CPU path (SE_VULKAN_MOTION_GPU_HISTORY=0) entry for entry.
struct Control {
    uint count,previous_count,has_history,main_view;
    uint main_live,family_count,previous_source_units,previous_mask;
    uint next_mask;float faded;uint2 camera_x,camera_y,camera_z;
};
[[vk::push_constant]] ConstantBuffer<Control> control;
[[vk::binding(0,0)]] ByteAddressBuffer Actors;
[[vk::binding(1,0)]] StructuredBuffer<uint2> Families; // type, fade
[[vk::binding(2,0)]] ByteAddressBuffer PreviousHistory;
[[vk::binding(3,0)]] StructuredBuffer<uint> PreviousHash;
[[vk::binding(4,0)]] RWByteAddressBuffer NextHistory;
[[vk::binding(5,0)]] RWStructuredBuffer<uint> NextHash;
[[vk::binding(6,0)]] RWByteAddressBuffer Headers;
// History entry, 80 B: owner, generation, rows[12], source_first, source_count, type, fade, active, pad.
static const uint kActor=320,kEntry=80;
uint key_hash(uint owner,uint generation){
    uint h=owner*0x9E3779B1u^(generation+0x7F4A7C15u)*0x85EBCA77u;h^=h>>15;h*=0x2C1B3C6Du;h^=h>>12;return h;
}
double load_double(uint at){uint2 v=Actors.Load2(at);return asdouble(v.x,v.y);}
[numthreads(64,1,1)]
void main(uint3 thread:SV_DispatchThreadID){
    uint i=thread.x;if(i>=control.count)return;
    uint base=i*kActor;
    uint owner=Actors.Load(base+272),generation=Actors.Load(base+276),family=Actors.Load(base+280),flags=Actors.Load(base+284);
    uint source_first=Actors.Load(base+288),source_count=Actors.Load(base+292);uint2 hidden=Actors.Load2(base+308);
    double camera[3]={asdouble(control.camera_x.x,control.camera_x.y),asdouble(control.camera_y.x,control.camera_y.y),asdouble(control.camera_z.x,control.camera_z.y)};
    float rows[12];
    [unroll] for(uint row=0;row<3;++row){
        [unroll] for(uint column=0;column<3;++column)rows[row*4+column]=asfloat(Actors.Load(base+216+(row*3+column)*4));
        rows[row*4+3]=(float)(load_double(base+row*8)-camera[row]);
    }
    bool known=family<control.family_count;uint2 info=known?Families[family]:uint2(0xffffffffu,0);
    uint type=info.x;float fade=known&&info.y?control.faded:0.f;
    uint view=control.main_view;uint hidden_word=view<32?hidden.x:hidden.y;
    uint active=((flags&1)&&control.main_live&&!(hidden_word&(1u<<(view%32))))?1u:0u;
    // This frame's entry and hash slot.
    uint at=i*kEntry;
    NextHistory.Store2(at,uint2(owner,generation));
    [unroll] for(uint r=0;r<12;r+=4)NextHistory.Store4(at+8+r*4,uint4(asuint(rows[r]),asuint(rows[r+1]),asuint(rows[r+2]),asuint(rows[r+3])));
    NextHistory.Store4(at+56,uint4(source_first,source_count,type,asuint(fade)));NextHistory.Store2(at+72,uint2(active,0));
    uint h=key_hash(owner,generation);
    for(uint probe=0,slot=h&control.next_mask;probe<=control.next_mask;++probe,slot=(slot+1)&control.next_mask){
        uint prior;InterlockedCompareExchange(NextHash[slot],0u,i+1,prior);if(prior==0)break;
    }
    // Last frame's header for this actor.
    uint found=0xffffffffu;
    if(control.has_history&1){ // bit 1: last frame's history exists; bit 2: its source snapshot is uploaded
        if(i<control.previous_count&&all(PreviousHistory.Load2(i*kEntry)==uint2(owner,generation)))found=i;
        else for(uint probe=0,slot=h&control.previous_mask;probe<=control.previous_mask;++probe,slot=(slot+1)&control.previous_mask){
            uint value=PreviousHash[slot];if(value==0)break;uint candidate=value-1;
            if(candidate<control.previous_count&&all(PreviousHistory.Load2(candidate*kEntry)==uint2(owner,generation))){found=candidate;break;}
        }
    }
    uint4 header[4]={uint4(0,0,0,0),uint4(0,0,0,0),uint4(0,0,0,0),uint4(0,0,0,0)};
    if(found!=0xffffffffu){
        uint prior=found*kEntry;uint4 range=PreviousHistory.Load4(prior+56);uint prior_active=PreviousHistory.Load(prior+72);
        if(prior_active&&range.z==type&&range.y==source_count){
            header[0]=PreviousHistory.Load4(prior+8);header[1]=PreviousHistory.Load4(prior+24);header[2]=PreviousHistory.Load4(prior+40);
            uint units=control.previous_source_units;
            uint valid=1u|(((control.has_history&2)&&range.x<=units&&range.y<=units-range.x)?2u:0u);
            header[3]=uint4(range.x,range.y,valid,range.w);
        }
    }
    uint out_at=i*64;[unroll] for(uint k=0;k<4;++k)Headers.Store4(out_at+k*16,header[k]);
}
