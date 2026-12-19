#pragma once
#include <stdint.h>
/* Resident voxel cells. Managed code commits each voxel cell's parts (one world recipe per material part) when the
 * cell's meshes or materials change, and sends one record per drawn cell a frame. Native writes the voxel object
 * constants of every part from its cell record and appends the draws after the queued world (with the OLD cells),
 * so a steady frame sends no per-part voxel packets. */
/* Byte offsets of the voxel "Object" constant block, per layout (0: single material, 1: triple material). */
typedef struct SevkVoxelLayout {
    uint32_t size,bytes,lod,offset,scale,radius,start,center,row0,row1,row2,color,emissive,alpha,reserved0,reserved1;
} SevkVoxelLayout;
/* part_count 0 removes the cell; otherwise the cell's parts are replaced by parts[part_offset..+part_count). */
typedef struct SevkVoxelCommit {uint64_t handle;uint32_t part_offset,part_count;} SevkVoxelCommit;
typedef struct SevkVoxelPart {uint64_t recipe;uint32_t layout,reserved;} SevkVoxelPart;
/* A part named by its world recipe's definition (the SevkWorldRecipe fields) instead of a registered handle: the
 * commit keeps the cell's recipe at the same position when it is live and its definition is unchanged, and
 * registers the others itself, so the producer needs no registration call. */
typedef struct SevkVoxelDefinedPart {uint32_t layout,pipeline,object_bytes,reserved;uint64_t mesh,color,normal,extensions,alpha;} SevkVoxelDefinedPart;
/* One drawn cell. rows: the camera-relative object matrix as the constant block's matrix_row0..2.
 * spherize_start is the shader's spherizeStart (radius*1.1, or 0 without spherization). */
typedef struct SevkVoxelRecord {
    uint64_t handle;
    float rows[12];
    float offset[3],lod,scale,dither,spherize_radius,spherize_start;
    float spherize_center[3],origin[3],radius;
    uint32_t flags,cascades,reserved;
} SevkVoxelRecord;
/* records/draws/stale/object_bytes: the last emitted frame; frames, draws_total, stale_total: since creation. */
typedef struct SevkVoxelCellStats {uint32_t size,cells,parts,records,draws,stale,frames,reserved;uint64_t object_bytes,draws_total,stale_total;
    /* Since creation, inside the native calls (the wait to enter a call is not included): voxel mesh batches
       (sevk_apply_voxel_meshes) by step, and batched recipe registrations. */
    uint64_t mesh_batches,mesh_uploads,mesh_removes,mesh_settle_ns,mesh_upload_ns,mesh_remove_ns,recipe_batches,recipe_count,recipe_ns,recipe_validate_ns,remove_invalidate_ns,remove_collect_ns,recipes_reused,
    /* Defined commits that found a mesh missing (a deferred mesh batch still queued behind the recording) and waited
       for the recording to end, and that wait. */
    mesh_waits,mesh_wait_ns,
    /* Voxel draw-index runs (SE_VULKAN_VOXEL_INDEXED=1): indirect draws issued and the voxel draws they covered. A
       caller may pass an older size (176, 160, 152) and gets that prefix. */
    indexed_runs_total,indexed_draws_total;} SevkVoxelCellStats;
SEVK_API int32_t SEVK_CALL sevk_voxel_layout(void* ctx,uint32_t layout,const SevkVoxelLayout* value);
/* After the frame's world queue and before sevk_cells_emit: applies the commits, then holds the records for the
 * frame's cell emission. */
SEVK_API int32_t SEVK_CALL sevk_voxel_cells_queue(void* ctx,const SevkVoxelCommit* commits,uint32_t commit_count,const SevkVoxelPart* parts,uint32_t part_count,const SevkVoxelRecord* records,uint32_t record_count);
/* sevk_voxel_cells_queue with defined parts. recipe_count/recipe_ns in the stats include these registrations;
 * recipes_reused counts the parts that kept their recipe. */
SEVK_API int32_t SEVK_CALL sevk_voxel_cells_queue_defined(void* ctx,const SevkVoxelCommit* commits,uint32_t commit_count,const SevkVoxelDefinedPart* parts,uint32_t part_count,const SevkVoxelRecord* records,uint32_t record_count);
SEVK_API int32_t SEVK_CALL sevk_voxel_cells_stats(void* ctx,SevkVoxelCellStats* stats);
