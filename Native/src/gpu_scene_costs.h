#pragma once
#include <array>
#include <cstdint>
#include <chrono>
#include <cstdlib>
#include <cstring>

// Process-local diagnostic counters. Ordinary comparison runs do not read a
// clock. Unlike strided critical scopes, these include every rare publication.
struct GpuSceneCosts {
    enum Kind {Snapshot,Capacity,Initialize,InitRanges,InitBuffers,InitPipeline,
        StockPublication,DeltaIndices,DeltaInputs,DeltaAppearance,
        FrameValidation,StockGeometry,RecordingMembership,OwnedBindings,
        // Counts only (no time): why an in-place membership change fell back to a full publication.
        PlaceNoSlots,PlaceNewFamily,PlaceNoSourceRows,PlaceCapacity,PlaceRanges,
        RangeRepartition,
        // A full publication (publish_gpu_scene) end to end, its wait for an idle scene, and its one zero-fill submission.
        PublishTotal,PublishIdle,InitFills,
        // New families appended to the published topology in place (gpu_scene_append_families) instead of a publication.
        AppendFamilies,
        // queue_gpu_scene_frame's whole body, to set against the export's managed wall time (lock, gates, deferred calls).
        QueueBody,
        // Its parts: the changed-actor list, the per-actor staging and apply, and a count (no time) of changed actors.
        QueueChanged,QueueApply,QueueChangedActors,
        // gpu_scene_append_families' parts: planning (before the commit) and its wait for an idle scene.
        AppendFamiliesPlan,AppendFamiliesIdle,Count};
    bool enabled=[](){auto value=std::getenv("SE_VULKAN_CPU_DETAIL");return value&&std::strcmp(value,"1")==0;}();
    std::array<uint64_t,Count*2> values{};
};
inline void gpu_scene_count(GpuSceneCosts& c,GpuSceneCosts::Kind k){if(c.enabled)++c.values[k*2];}
struct GpuSceneCostScope {
    GpuSceneCosts* costs;GpuSceneCosts::Kind kind;
    std::chrono::steady_clock::time_point start{};
    GpuSceneCostScope(GpuSceneCosts& c,GpuSceneCosts::Kind k):costs(c.enabled?&c:nullptr),kind(k){if(costs)start=std::chrono::steady_clock::now();}
    ~GpuSceneCostScope(){if(costs){++costs->values[kind*2];costs->values[kind*2+1]+=uint64_t(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now()-start).count());}}
};
