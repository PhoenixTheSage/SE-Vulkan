#pragma once
#define SEVK_CRITICAL_ROWS 22
/* Diagnostic only. Select every stride-th begun ticket; aggregate it only after submission. Owner/worker
 * scopes and API scopes overlap. CPU time is quantized Windows thread time;
 * cycles are never converted to milliseconds. API time includes loader,
 * validation layers and driver work, not the driver alone. */
typedef struct SevkCriticalRow {uint64_t calls,wall_ns,cpu_100ns,cycles,cpu_reads;} SevkCriticalRow;
typedef struct SevkCriticalProfile {
    uint32_t size,abi_version,enabled,stride;
    uint64_t begun,completed,selected,counter_overhead_ns;
    SevkCriticalRow rows[SEVK_CRITICAL_ROWS];
} SevkCriticalProfile;
/* One sampled recording whose RecordOwner wall time reached SE_VULKAN_SLOW_RECORD_US (default 4000): each row's wall
 * time and cycles summed over the frame's lanes, and when it finished (steady clock, ns). */
typedef struct SevkSlowRecording {uint64_t id,end_ns,wall_ns[SEVK_CRITICAL_ROWS],cycles[SEVK_CRITICAL_ROWS];} SevkSlowRecording;
SEVK_API int32_t SEVK_CALL sevk_critical_begin(void* ctx,uint32_t stride);
/* Takes the slow recordings kept since the last call (at most 4096) and clears them. */
SEVK_API int32_t SEVK_CALL sevk_critical_slow_recordings(void* ctx,SevkSlowRecording* out,uint32_t capacity,uint32_t* written);
SEVK_API int32_t SEVK_CALL sevk_critical_profile(void* ctx,SevkCriticalProfile* profile);

/* Diagnostic stage ticket: 0 begin, 1 detach build, 2 attach launch, 3 discard if unopened. */
SEVK_API int32_t SEVK_CALL sevk_critical_stage(void* ctx,uint32_t operation,uint32_t stride,uint64_t* ticket);
